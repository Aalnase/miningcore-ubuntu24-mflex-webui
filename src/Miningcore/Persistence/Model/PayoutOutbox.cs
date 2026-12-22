using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Miningcore.Persistence.Model;

public enum PayoutOutboxStatus
{
    Prepared,
    Broadcasting,
    Broadcast,
    Completed,
    Unknown,
    Failed,
    IdentityMismatch,
    Abandoned,
}

public enum PayoutOutboxPrepareResult
{
    Inserted,
    ExistingPrepared,
    ExistingBroadcasting,
    ExistingBroadcast,
    ExistingCompleted,
    ExistingUnknown,
    ExistingFailed,
    ExistingIdentityMismatch,
    Conflict,
}

public sealed record PayoutOutboxOutput(string Address, decimal Amount);

public sealed record PayoutBalanceReservation(string Address, decimal Amount, DateTime Updated);

public sealed record PayoutSideEffectIdentity(string NetworkId, string DaemonId, string WalletId)
{
    public static PayoutSideEffectIdentity Normalize(PayoutSideEffectIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new(NormalizeHash(identity.NetworkId, "network"),
            NormalizeHash(identity.DaemonId, "daemon"),
            NormalizeHash(identity.WalletId, "wallet"));
    }

    private static string NormalizeHash(string value, string name)
    {
        if(value?.Length != 64 ||
            value.Any(x => x is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidOperationException($"Payout {name} identity is invalid");
        return value;
    }
}

public sealed record PayoutOutboxRecord(
    string BatchKey,
    string SourceKey,
    string PoolId,
    string Coin,
    PayoutOutboxOutput[] Outputs,
    PayoutSideEffectIdentity SideEffectIdentity,
    PayoutOutboxStatus Status,
    string TransactionId,
    DateTime Created,
    DateTime Updated)
{
    public PayoutBalanceReservation[] Reservations { get; init; } = [];
    public string PaymentGeneration { get; init; }
    public string ClaimOwner { get; init; }
    public long ClaimFencing { get; init; }
    public DateTime? ClaimExpires { get; init; }
    public string CandidateTransactionId { get; init; }
}

public sealed record PayoutBroadcastClaim(string Owner, long Fencing, DateTime Expires);

public sealed record PayoutOutboxReconciliationAudit(
    string Action,
    string Proof,
    string RequestSha256,
    string Actor);

public sealed record PayoutOutboxIntent
{
    public string BatchKey { get; init; }
    public string SourceKey { get; init; }
    public string PoolId { get; init; }
    public string Coin { get; init; }
    public PayoutOutboxOutput[] Outputs { get; init; }
    public PayoutBalanceReservation[] Reservations { get; init; }
    public string PaymentGeneration { get; init; }
    public PayoutSideEffectIdentity SideEffectIdentity { get; init; }
    public PayoutOutboxStatus Status { get; init; } = PayoutOutboxStatus.Prepared;
    public string TransactionId { get; init; }
    public DateTime Created { get; init; }
    public DateTime Updated { get; init; }

    public string GetCorrelationComment(string prefix)
    {
        if(string.IsNullOrWhiteSpace(prefix))
            throw new ArgumentException("Payout comment prefix is required", nameof(prefix));
        if(string.IsNullOrWhiteSpace(BatchKey))
            throw new InvalidOperationException("Payout batch key is required for wallet correlation");

        return $"{prefix.Trim()} {BatchKey}";
    }

    public static PayoutOutboxIntent Create(string poolId, string coin, string sourceKey,
        IEnumerable<PayoutOutboxOutput> outputs, PayoutSideEffectIdentity sideEffectIdentity, DateTime now)
    {
        throw new InvalidOperationException(
            "Payout reservations and payment generation are required for durable outbox intents");
    }

    public static PayoutOutboxIntent Create(string poolId, string coin, string sourceKey,
        IEnumerable<PayoutOutboxOutput> outputs, PayoutSideEffectIdentity sideEffectIdentity,
        IEnumerable<PayoutBalanceReservation> reservations, string paymentGeneration, DateTime now)
    {
        if(string.IsNullOrWhiteSpace(poolId) || string.IsNullOrWhiteSpace(coin))
            throw new ArgumentException("Pool and coin are required");
        if(string.IsNullOrWhiteSpace(sourceKey))
            throw new ArgumentException("Source key is required", nameof(sourceKey));

        var canonical = outputs?
            .OrderBy(x => x.Address, StringComparer.Ordinal)
            .ThenBy(x => x.Amount)
            .ToArray() ?? [];

        if(canonical.Length == 0 || canonical.Any(x =>
            string.IsNullOrWhiteSpace(x.Address) || x.Amount <= 0))
            throw new ArgumentException("Payout outputs must have an address and positive amount");

        if(canonical.GroupBy(x => x.Address, StringComparer.Ordinal).Any(x => x.Count() != 1))
            throw new ArgumentException("Payout outputs must contain unique addresses");

        var canonicalReservations = reservations?
            .OrderBy(x => x.Address, StringComparer.Ordinal)
            .ToArray() ?? [];
        if(canonicalReservations.Length != canonical.Length || canonicalReservations.Any(x =>
            string.IsNullOrWhiteSpace(x.Address) || x.Amount <= 0 || x.Updated == default) ||
            canonicalReservations.GroupBy(x => x.Address, StringComparer.Ordinal).Any(x => x.Count() != 1))
            throw new ArgumentException("Payout reservations must uniquely cover every output");
        if(canonical.Where((output, index) => output.Address != canonicalReservations[index].Address ||
            output.Amount != canonicalReservations[index].Amount).Any())
            throw new ArgumentException("Payout reservations must exactly match payout outputs");

        var generation = NormalizeHash(paymentGeneration, "payment generation");

        var identity = PayoutSideEffectIdentity.Normalize(sideEffectIdentity);
        var canonicalSourceKey = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(sourceKey)));
        var keyMaterial = new StringBuilder()
            .Append(poolId).Append('\n')
            .Append(coin).Append('\n')
            .Append(canonicalSourceKey).Append('\n')
            .Append(identity.NetworkId).Append('\n')
            .Append(identity.DaemonId).Append('\n')
            .Append(identity.WalletId).Append('\n')
            .Append(generation).Append('\n');

        for(var i = 0; i < canonical.Length; i++)
        {
            var output = canonical[i];
            var reservation = canonicalReservations[i];
            keyMaterial.Append(output.Address).Append('\0')
                .Append(output.Amount.ToString("G29", CultureInfo.InvariantCulture)).Append('\0')
                .Append(reservation.Updated.ToUniversalTime().Ticks).Append('\n');
        }

        var batchKey = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial.ToString())));

        return new PayoutOutboxIntent
        {
            BatchKey = batchKey,
            SourceKey = canonicalSourceKey,
            PoolId = poolId,
            Coin = coin,
            Outputs = canonical,
            Reservations = canonicalReservations,
            PaymentGeneration = generation,
            SideEffectIdentity = identity,
            Created = now,
            Updated = now,
        };
    }

    private static string NormalizeHash(string value, string name)
    {
        if(value?.Length != 64 ||
            value.Any(x => x is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidOperationException($"Payout {name} is invalid");
        return value;
    }
}

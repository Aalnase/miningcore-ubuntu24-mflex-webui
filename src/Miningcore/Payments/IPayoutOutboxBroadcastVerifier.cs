using Miningcore.Persistence.Model;

namespace Miningcore.Payments;

public interface IPayoutOutboxBroadcastVerifier
{
    /// <summary>
    /// Authenticates a wallet transaction against the exact durable payout intent and
    /// returns non-secret canonical audit evidence. Implementations must query the
    /// configured daemon/wallet; caller-supplied prose is never evidence.
    /// </summary>
    Task<string> VerifyAsync(PayoutOutboxRecord record, string transactionId, CancellationToken ct);
}

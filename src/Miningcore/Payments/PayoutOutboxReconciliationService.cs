using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Miningcore.Payments;

public sealed class PayoutOutboxReconciliationRequest
{
    public string Action { get; set; }
    public string BatchKey { get; set; }
    public PayoutOutboxStatus ExpectedStatus { get; set; }
    public DateTime ExpectedUpdated { get; set; }
    public string TransactionId { get; set; }
    public bool AcceptDuplicateSendRisk { get; set; }
}

public sealed class PayoutOutboxReconciliationService(
    IConnectionFactory cf,
    IPayoutOutboxRepository repository,
    IPayoutOutboxBroadcastVerifier verifier)
{
    public async Task<string> ExecuteFileAsync(string requestFile, CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(requestFile))
            throw new InvalidOperationException("Reconciliation request file is required");

        PayoutOutboxReconciliationRequest request;
        string json;
        try
        {
            json = await SecureReconciliationRequestFile.ReadAsync(requestFile, ct);
            var root = JObject.Parse(json, new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error,
            });
            var propertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var property in root.Properties())
            {
                if(!propertyNames.Add(property.Name))
                    throw new JsonReaderException(
                        $"Duplicate reconciliation request property '{property.Name}'");
            }
            var serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                MissingMemberHandling = MissingMemberHandling.Error,
                Converters = [new StringEnumConverter { AllowIntegerValues = false }],
            });
            request = root.ToObject<PayoutOutboxReconciliationRequest>(serializer);
        }
        catch(Exception ex) when(ex is IOException or JsonException)
        {
            throw new InvalidOperationException($"Invalid reconciliation request file: {ex.Message}", ex);
        }

        var requestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        var result = await ExecuteAsync(request, requestHash, GetActor(), ct);
        return $"{result}; request-sha256={requestHash}";
    }

    internal async Task<string> ExecuteAsync(PayoutOutboxReconciliationRequest request,
        CancellationToken ct)
    {
        var json = JsonConvert.SerializeObject(request);
        var requestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        return await ExecuteAsync(request, requestHash, GetActor(), ct);
    }

    private async Task<string> ExecuteAsync(PayoutOutboxReconciliationRequest request, string requestHash,
        string actor, CancellationToken ct)
    {
        if(request == null || !IsCanonicalSha256Hex(request.BatchKey))
            throw new InvalidOperationException("Reconciliation batch key must be a 64-character hex value");
        if(request.ExpectedUpdated == default)
            throw new InvalidOperationException("Expected database update timestamp is required");
        if(request.ExpectedUpdated.Kind != DateTimeKind.Utc)
            throw new InvalidOperationException("Expected database update timestamp must be UTC");
        var attach = string.Equals(request.Action, "attach-verified-broadcast", StringComparison.Ordinal);
        var abandon = string.Equals(request.Action, "abandon-ambiguous-broadcast", StringComparison.Ordinal);
        if(!attach && !abandon)
            throw new InvalidOperationException("Unsupported payout reconciliation action");
        if(attach)
        {
            if(request.ExpectedStatus is not (PayoutOutboxStatus.Broadcasting or PayoutOutboxStatus.Unknown))
                throw new InvalidOperationException(
                    "Verified broadcast may only reconcile broadcasting or unknown batches");
            if(!IsCanonicalSha256Hex(request.TransactionId))
                throw new InvalidOperationException(
                    "Reconciliation transaction id must be a canonical lowercase 64-character hex value");
            if(request.AcceptDuplicateSendRisk)
                throw new InvalidOperationException("Verified broadcast attach must not accept duplicate-send risk");
        }
        else
        {
            if(request.ExpectedStatus is not (PayoutOutboxStatus.Broadcasting or PayoutOutboxStatus.Unknown or
                PayoutOutboxStatus.Failed) ||
                request.TransactionId != null)
                throw new InvalidOperationException(
                    "Only a broadcasting, unknown, or failed batch without a transaction id may be abandoned");
            if(!request.AcceptDuplicateSendRisk)
                throw new InvalidOperationException(
                    "Ambiguous broadcast abandonment requires explicit duplicate-send risk acceptance");
        }

        using var con = await cf.OpenConnectionAsync();
        var record = await repository.GetByBatchKeyAsync(con, request.BatchKey, ct) ??
            throw new InvalidOperationException($"Payout batch {request.BatchKey} does not exist");

        if(record.Status != request.ExpectedStatus || record.Updated != request.ExpectedUpdated)
            throw new InvalidOperationException(
                $"Payout batch {request.BatchKey} changed since operator verification");
        if(abandon)
        {
            if(record.CandidateTransactionId != null)
                throw new InvalidOperationException(
                    $"Payout batch {request.BatchKey} has a durable candidate and must attach it instead");
            await repository.AbandonAmbiguousBroadcastAsync(con, request.BatchKey, request.ExpectedStatus,
                request.ExpectedUpdated, "operator-explicit-duplicate-send-risk-acceptance-v1",
                requestHash, actor, ct);
            return $"abandoned ambiguous payout batch {request.BatchKey}; WARNING: future payout can duplicate an unseen prior send";
        }
        if(record.CandidateTransactionId != null &&
            !string.Equals(record.CandidateTransactionId, request.TransactionId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Reconciliation transaction id does not match payout batch {request.BatchKey} durable candidate");

        var proof = await verifier.VerifyAsync(record, request.TransactionId, ct);
        if(string.IsNullOrWhiteSpace(proof))
            throw new InvalidOperationException("Broadcast verifier returned no authenticated evidence");

        await repository.AttachVerifiedBroadcastAsync(con, request.BatchKey, request.ExpectedStatus,
            request.ExpectedUpdated, request.TransactionId, proof, requestHash, actor, ct);
        return $"attached verified broadcast {request.TransactionId} to payout batch {request.BatchKey}";
    }

    private static bool IsCanonicalSha256Hex(string value) => value?.Length == 64 &&
        value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

    private static string GetActor() => $"{Environment.UserName}@{Environment.MachineName}";
}

namespace Miningcore.Blockchain.Bitcoin.Configuration;

/// <summary>
/// Process-local activation bridge used only after the installer has committed and hash-verified
/// the final upgrade configuration. A normal process start does not need an override because it
/// reads the final enabled value directly from config.json.
/// </summary>
public sealed class FbRuntimeActivationState
{
    private readonly object sync = new();
    private HashSet<string> enabledPoolIds = new(StringComparer.Ordinal);

    public bool IsEnabled(string poolId)
    {
        lock(sync)
            return !string.IsNullOrEmpty(poolId) && enabledPoolIds.Contains(poolId);
    }

    public void ReplaceEnabledPoolIds(IEnumerable<string> poolIds)
    {
        ArgumentNullException.ThrowIfNull(poolIds);
        var replacement = new HashSet<string>(poolIds, StringComparer.Ordinal);
        if(replacement.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("FB runtime activation contains an invalid pool id", nameof(poolIds));

        lock(sync)
            enabledPoolIds = replacement;
    }

    public string[] SnapshotEnabledPoolIds()
    {
        lock(sync)
            return enabledPoolIds.Order(StringComparer.Ordinal).ToArray();
    }
}

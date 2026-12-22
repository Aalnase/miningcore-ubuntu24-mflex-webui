namespace Miningcore.Blockchain.Bitcoin;

/// <summary>
/// Immutable payout routing captured at authorization and copied to each miner-specific job.
/// ParentMflexAddress is always an address validated by the parent daemon.
/// </summary>
public sealed record RewardSnapshot(
    MergeMiningPayoutMode Mode,
    string FbAddress,
    string ParentMflexAddress);

public sealed record MergeMiningRewardRoutingResult(bool Success, RewardSnapshot Snapshot, string Error)
{
    public static MergeMiningRewardRoutingResult Ok(RewardSnapshot snapshot) => new(true, snapshot, null);
    public static MergeMiningRewardRoutingResult Fail(string error) => new(false, null, error);
}

public static class MergeMiningRewardRouter
{
    public static async Task<MergeMiningRewardRoutingResult> ResolveAsync(
        MergeMiningLoginOptions options,
        bool featureReady,
        string treasuryMflexAddress,
        Func<string, CancellationToken, Task<bool>> validateParent,
        Func<string, CancellationToken, Task<bool>> validateFb,
        CancellationToken ct)
    {
        if(options == null)
            return MergeMiningRewardRoutingResult.Fail("Invalid merge-mining login");

        if(!featureReady)
            return MergeMiningRewardRoutingResult.Fail("FB payout routing is not available");

        async Task<bool> ParentValid(string address) =>
            !string.IsNullOrWhiteSpace(address) && await validateParent(address, ct);
        async Task<bool> FbValid() => await validateFb(options.LoginAddress, ct);

        switch(options.Mode)
        {
            case MergeMiningPayoutMode.Auto:
                var autoFbValid = await FbValid();
                var autoParentValid = await ParentValid(options.LoginAddress);

                // Shared address formats (BTC parent + FB child): a plain login is a parent-only login.
                // FB rewards need an explicit fb=FB_ADDRESS; never route parent rewards away implicitly.
                if(autoFbValid && autoParentValid)
                    return MergeMiningRewardRoutingResult.Ok(new(
                        MergeMiningPayoutMode.LegacyMflex, null, options.LoginAddress));

                if(autoFbValid)
                {
                    if(!await ParentValid(treasuryMflexAddress))
                        return MergeMiningRewardRoutingResult.Fail("Pool MFLEX reward address is invalid");

                    return MergeMiningRewardRoutingResult.Ok(new(
                        MergeMiningPayoutMode.Fb, options.LoginAddress, treasuryMflexAddress));
                }

                if(autoParentValid)
                    return MergeMiningRewardRoutingResult.Ok(new(
                        MergeMiningPayoutMode.LegacyMflex, null, options.LoginAddress));

                return MergeMiningRewardRoutingResult.Fail("Address is invalid on both payout chains");

            case MergeMiningPayoutMode.Fb:
                if(!await FbValid())
                    return MergeMiningRewardRoutingResult.Fail("Invalid FB payout address");
                if(!await ParentValid(treasuryMflexAddress))
                    return MergeMiningRewardRoutingResult.Fail("Pool MFLEX reward address is invalid");
                return MergeMiningRewardRoutingResult.Ok(new(options.Mode, options.LoginAddress, treasuryMflexAddress));

            case MergeMiningPayoutMode.Dual:
            case MergeMiningPayoutMode.Mflex:
                if(!await FbValid())
                    return MergeMiningRewardRoutingResult.Fail("Invalid FB login address");
                if(!await ParentValid(options.MflexAddress))
                    return MergeMiningRewardRoutingResult.Fail("Invalid MFLEX payout address");
                return MergeMiningRewardRoutingResult.Ok(new(
                    options.Mode,
                    options.Mode == MergeMiningPayoutMode.Mflex ? null : options.LoginAddress,
                    options.MflexAddress));

            case MergeMiningPayoutMode.ParentDual:
                if(!await ParentValid(options.LoginAddress))
                    return MergeMiningRewardRoutingResult.Fail("Invalid parent-chain payout address");
                if(string.IsNullOrWhiteSpace(options.FbAddress) || !await validateFb(options.FbAddress, ct))
                    return MergeMiningRewardRoutingResult.Fail("Invalid FB payout address");
                return MergeMiningRewardRoutingResult.Ok(new(
                    MergeMiningPayoutMode.Dual, options.FbAddress, options.LoginAddress));

            default:
                return MergeMiningRewardRoutingResult.Fail("Unsupported payout mode");
        }
    }
}

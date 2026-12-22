using System.Globalization;

namespace Miningcore.Blockchain.Bitcoin;

public enum MergeMiningPayoutMode
{
    Auto,
    Fb,
    Dual,
    Mflex,
    LegacyMflex,
    UnroutedAuxPow,
    // Login address = parent-chain payout address, password fb=FB_ADDRESS. Appended last so stored
    // numeric enum values of existing reward snapshots keep their meaning.
    ParentDual,
}

public sealed record MergeMiningLoginOptions(
    MergeMiningPayoutMode Mode,
    string LoginAddress,
    string Worker,
    string MflexAddress,
    string DifficultyControl,
    string FbAddress = null);

public sealed record MergeMiningLoginParseResult(
    bool Success,
    MergeMiningLoginOptions Options,
    string Error)
{
    public static MergeMiningLoginParseResult Ok(MergeMiningLoginOptions options) => new(true, options, null);
    public static MergeMiningLoginParseResult Fail(string error) => new(false, null, error);
}

public static class MergeMiningLoginParser
{
    public static MergeMiningLoginParseResult Parse(string workerValue, string password)
    {
        if(string.IsNullOrWhiteSpace(workerValue))
            return MergeMiningLoginParseResult.Fail("Missing payout address");

        var workerParts = workerValue.Split('.', 2);
        var loginAddress = workerParts[0].Trim();
        var worker = workerParts.Length > 1 ? workerParts[1].Trim() : string.Empty;

        if(string.IsNullOrWhiteSpace(loginAddress))
            return MergeMiningLoginParseResult.Fail("Missing payout address");

        var mode = MergeMiningPayoutMode.Auto;
        string mflexAddress = null;
        string fbAddress = null;
        string difficultyControl = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if(!string.IsNullOrWhiteSpace(password) && !password.Trim().Equals("x", StringComparison.OrdinalIgnoreCase))
        {
            var rawParts = password.Split(';', StringSplitOptions.TrimEntries);
            var strictRoutingControls = rawParts.Any(rawPart =>
            {
                var candidate = rawPart.Split('=', 2);
                return candidate.Length == 2 &&
                    (candidate[0].Trim().Equals("mode", StringComparison.OrdinalIgnoreCase) ||
                     candidate[0].Trim().Equals("mflex", StringComparison.OrdinalIgnoreCase) ||
                     candidate[0].Trim().Equals("fb", StringComparison.OrdinalIgnoreCase));
            });

            foreach(var rawPart in rawParts)
            {
                var pair = rawPart.Split('=', 2);
                if(pair.Length != 2 || string.IsNullOrWhiteSpace(pair[0]) || string.IsNullOrWhiteSpace(pair[1]))
                {
                    if(strictRoutingControls)
                        return MergeMiningLoginParseResult.Fail($"Invalid password control '{rawPart}'");
                    continue;
                }

                var key = pair[0].Trim();
                var value = pair[1].Trim();

                if(!seen.Add(key))
                    return MergeMiningLoginParseResult.Fail($"Duplicate password control '{key}'");

                switch(key.ToLowerInvariant())
                {
                    case "mode":
                        mode = value.ToLowerInvariant() switch
                        {
                            "fb" => MergeMiningPayoutMode.Fb,
                            "dual" => MergeMiningPayoutMode.Dual,
                            "mflex" => MergeMiningPayoutMode.Mflex,
                            _ => (MergeMiningPayoutMode) (-1),
                        };

                        if((int) mode < 0)
                            return MergeMiningLoginParseResult.Fail($"Unknown payout mode '{value}'");
                        break;

                    case "mflex":
                        mflexAddress = value;
                        break;

                    case "fb":
                        fbAddress = value;
                        break;

                    case "d":
                    case "sd":
                        if(difficultyControl != null)
                            return MergeMiningLoginParseResult.Fail("Use either d or sd, not both");

                        if(!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
                            out var difficulty) || !double.IsFinite(difficulty) || difficulty <= 0)
                            return MergeMiningLoginParseResult.Fail($"Invalid difficulty control '{rawPart}'");

                        difficultyControl = rawPart;
                        break;

                    default:
                        if(strictRoutingControls)
                            return MergeMiningLoginParseResult.Fail($"Unknown password control '{key}'");
                        break;
                }
            }
        }

        if(fbAddress != null)
        {
            if(seen.Contains("mode") || mflexAddress != null)
                return MergeMiningLoginParseResult.Fail("fb=FB_ADDRESS cannot be combined with mode or mflex");

            return MergeMiningLoginParseResult.Ok(new MergeMiningLoginOptions(
                MergeMiningPayoutMode.ParentDual, loginAddress, worker, null, difficultyControl, fbAddress));
        }

        if(mode is MergeMiningPayoutMode.Dual or MergeMiningPayoutMode.Mflex && string.IsNullOrWhiteSpace(mflexAddress))
            return MergeMiningLoginParseResult.Fail("Payout mode requires mflex=MFLEX_ADDRESS");

        if(mode is MergeMiningPayoutMode.Auto or MergeMiningPayoutMode.Fb && !string.IsNullOrWhiteSpace(mflexAddress))
            return MergeMiningLoginParseResult.Fail("mflex address requires mode=dual or mode=mflex");

        return MergeMiningLoginParseResult.Ok(new MergeMiningLoginOptions(
            mode, loginAddress, worker, mflexAddress, difficultyControl));
    }
}

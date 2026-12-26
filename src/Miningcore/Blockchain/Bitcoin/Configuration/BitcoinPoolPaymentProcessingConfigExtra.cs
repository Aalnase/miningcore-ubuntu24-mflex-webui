using Miningcore.Payments;

namespace Miningcore.Blockchain.Bitcoin.Configuration;

public class BitcoinPoolPaymentProcessingConfigExtra
{
    /// <summary>
    /// Wallet Password if the daemon is running with an encrypted wallet (used for unlocking wallet during payment processing)
    /// </summary>
    public string WalletPassword { get; set; }

    /// <summary>
    /// if True, miners pay payment tx fees
    /// </summary>
    public bool MinersPayTxFees { get; set; }

    /// <summary>
    /// Require a durable PostgreSQL outbox before broadcasting payouts.
    /// </summary>
    public bool PayoutOutboxEnabled { get; set; }

    /// <summary>
    /// Minimum number of full days between completed payout batches. Zero disables scheduling.
    /// </summary>
    public int PayoutIntervalDays { get; set; }

    /// <summary>4 selects fixed four-hour UTC slots; zero retains the days policy.</summary>
    public int PayoutIntervalHours { get; set; }

    public bool HasPayoutSchedule() => PayoutIntervalDays != 0 || PayoutIntervalHours != 0;

    public bool IsPayoutDue(DateTime now, DateTime? lastCompleted)
    {
        if(GetScheduleError() is { } error)
            throw new InvalidOperationException(error);

        return PayoutIntervalHours == 4
            ? PayoutSchedule.IsFourHourSlotDue(now, lastCompleted)
            : PayoutSchedule.IsDue(now, lastCompleted, PayoutIntervalDays);
    }

    public string GetScheduleError()
    {
        if(PayoutIntervalDays < 0)
            return "payoutIntervalDays must not be negative";
        if(PayoutIntervalHours is not (0 or 4))
            return "payoutIntervalHours must be 0 or 4";
        if(PayoutIntervalHours != 0 && PayoutIntervalDays != 0)
            return "payoutIntervalHours and payoutIntervalDays cannot both be enabled";
        if(HasPayoutSchedule() && !PayoutOutboxEnabled)
            return "payoutIntervalDays or payoutIntervalHours requires payoutOutboxEnabled";

        return null;
    }
}

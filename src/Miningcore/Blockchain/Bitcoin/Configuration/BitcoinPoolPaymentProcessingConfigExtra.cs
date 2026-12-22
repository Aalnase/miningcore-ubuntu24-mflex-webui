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
}

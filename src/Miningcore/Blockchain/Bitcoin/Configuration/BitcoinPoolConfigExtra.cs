using Miningcore.Configuration;
using Newtonsoft.Json.Linq;

namespace Miningcore.Blockchain.Bitcoin.Configuration;

public class BitcoinPoolConfigExtra
{
    /// <summary>
    /// Optional SHA256D AuxPoW child-chain merge-mining config.
    /// Initial use: BCH parent + Namecoin aux via createauxblock/submitauxblock.
    /// </summary>
    public AuxPowConfig AuxPow { get; set; }

    public BitcoinAddressType AddressType { get; set; } = BitcoinAddressType.Legacy;

    public string BechPrefix { get; set; } = "bc";

    /// <summary>
    /// Maximum number of tracked jobs.
    /// Default: 12 - you should increase this value if your blockrefreshinterval is higher than 300ms
    /// </summary>
    public int? MaxActiveJobs { get; set; }

    /// <summary>
    /// Set to true to limit RPC commands to old Bitcoin command set
    /// </summary>
    public bool? HasLegacyDaemon { get; set; }

    /// <summary>
    /// Set to true to fall back to multiple sendtoaddress RPC calls for payments
    /// </summary>
    public bool HasBrokenSendMany { get; set; } = false;

    /// <summary>
    /// Arbitrary string appended at end of coinbase tx
    /// Overrides property of same name from BitcoinTemplate
    /// </summary>
    public string CoinbaseTxComment { get; set; }

    /// <summary>
    /// Blocktemplate stream published via ZMQ
    /// </summary>
    public ZmqPubSubEndpointConfig BtStream { get; set; }

    /// <summary>
    /// Custom Arguments for getblocktemplate RPC
    /// </summary>
    public JToken GBTArgs { get; set; }
}

public class AuxPowConfig
{
    public bool Enabled { get; set; }
    public string Coin { get; set; }
    public string RpcUrl { get; set; }
    public string RpcUser { get; set; }
    public string RpcPassword { get; set; }
    public string RewardAddress { get; set; }
    public int ChainId { get; set; } = 1;
    public int ChainMerkleNonce { get; set; } = 0;

    /// <summary>
    /// How long pool startup waits for the AuxPoW child daemon to become ready (seconds, default 1800;
    /// 0 = single attempt, the legacy behaviour)
    /// </summary>
    public int? StartupWaitSeconds { get; set; }

    public FbFirstPayoutConfig FbFirstPayouts { get; set; }
}

public class FbFirstPayoutConfig
{
    public bool Enabled { get; set; }
    public string ParentRewardAddress { get; set; }
    public int MinimumConfirmations { get; set; } = 100;
    public decimal MinimumPayout { get; set; } = 1m;
    public int PaymentConfirmations { get; set; } = 1;
    public int SettlementIntervalSeconds { get; set; } = 60;
    public bool MinersPayTxFees { get; set; } = true;

    /// <summary>
    /// Pool fee in percent kept from each FB merged-mining reward (default 0 = credited in full)
    /// </summary>
    public decimal? PoolFeePercent { get; set; }

    /// <summary>
    /// UTC time from which PoolFeePercent applies; FB blocks found earlier are credited in full
    /// </summary>
    public DateTime? PoolFeeEffectiveFrom { get; set; }
}

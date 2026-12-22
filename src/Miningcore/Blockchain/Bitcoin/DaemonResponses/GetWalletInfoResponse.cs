using Newtonsoft.Json;

namespace Miningcore.Blockchain.Bitcoin.DaemonResponses;

public class BitcoinWalletInfo
{
    [JsonProperty("walletname")]
    public string WalletName { get; set; }

    [JsonProperty("format")]
    public string Format { get; set; }

    [JsonProperty("descriptors")]
    public bool? Descriptors { get; set; }

    [JsonProperty("private_keys_enabled")]
    public bool? PrivateKeysEnabled { get; set; }
}

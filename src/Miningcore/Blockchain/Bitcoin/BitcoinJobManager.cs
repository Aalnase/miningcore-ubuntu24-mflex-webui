using Autofac;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Blockchain.Bitcoin.DaemonResponses;
using Miningcore.Blockchain.Bitcoin.Custom.AdventurecoinJob;
using Miningcore.Configuration;
using Miningcore.Contracts;
using Miningcore.Crypto;
using Miningcore.Extensions;
using Miningcore.JsonRpc;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Rpc;
using Miningcore.Stratum;
using Miningcore.Time;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using Org.BouncyCastle.Crypto.Parameters;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Miningcore.Persistence.Model;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;

namespace Miningcore.Blockchain.Bitcoin;

public class BitcoinJobManager : BitcoinJobManagerBase<BitcoinJob>
{
    public BitcoinJobManager(
        IComponentContext ctx,
        IMasterClock clock,
        IMessageBus messageBus,
        IExtraNonceProvider extraNonceProvider,
        AuxPowCandidateSubmitter auxPowCandidateSubmitter,
        FbRuntimeActivationState fbRuntimeActivation,
        IConnectionFactory cf,
        IAuxPowCandidateRepository auxPowCandidateRepository) :
        base(ctx, clock, messageBus, extraNonceProvider)
    {
        this.auxPowCandidateSubmitter = auxPowCandidateSubmitter;
        this.fbRuntimeActivation = fbRuntimeActivation;
        this.cf = cf;
        this.auxPowCandidateRepository = auxPowCandidateRepository;
    }

    private BitcoinTemplate coin;
    private AuxPowConfig auxPowConfig;
    private AuxPowBlockTemplate currentAuxPowTemplate;
    private string auxPowNetworkId;
    private string auxPowDaemonId;
    private string parentNetworkId;
    private string parentDaemonId;
    private readonly HttpClient auxPowHttpClient = new();
    private readonly AuxPowCandidateSubmitter auxPowCandidateSubmitter;
    private readonly FbRuntimeActivationState fbRuntimeActivation;
    private readonly IConnectionFactory cf;
    private readonly IAuxPowCandidateRepository auxPowCandidateRepository;
    private readonly string auxPowRecoveryClaimOwner = $"miningcore-{Guid.NewGuid():N}";


// Multiflex / PoL is opt-in per pool via pool-config "extra".
// Supported shapes:
//   { "mflexEnabled": true }
//   { "mflex": { "enabled": true } }
//   { "polEnabled": true }
//   { "pol": { "enabled": true } }
private bool mflexEnabled;

private static bool ReadMflexEnabled(object extraObj)
{
    try
    {
        if(extraObj == null)
            return false;

        var extra = extraObj as JToken ?? JToken.FromObject(extraObj);

        var tok = extra.SelectToken("mflex.enabled") ??
                  extra.SelectToken("mflexEnabled") ??
                  extra.SelectToken("pol.enabled") ??
                  extra.SelectToken("polEnabled");

        if(tok == null)
            return false;

        return tok.Type switch
        {
            JTokenType.Boolean => tok.Value<bool>(),
            JTokenType.Integer => tok.Value<long>() != 0,
            JTokenType.String => bool.TryParse(tok.Value<string>(), out var b) && b,
            _ => false,
        };
    }
    catch
    {
        return false;
    }
}


private static AuxPowConfig ReadAuxPowConfig(object extraObj)
{
    try
    {
        if(extraObj == null)
            return null;

        var extra = extraObj as JToken ?? JToken.FromObject(extraObj);
        var tok = extra.SelectToken("auxPow") ?? extra.SelectToken("AuxPow") ?? extra.SelectToken("auxpow");
        if(tok == null || tok.Type == JTokenType.Null)
            return null;

        string S(params string[] names)
        {
            foreach(var name in names)
            {
                var v = tok.SelectToken(name);
                if(v != null && v.Type != JTokenType.Null)
                    return v.Value<string>();
            }
            return null;
        }

        int I(int def, params string[] names)
        {
            foreach(var name in names)
            {
                var v = tok.SelectToken(name);
                if(v != null && v.Type != JTokenType.Null && int.TryParse(v.ToString(), out var i))
                    return i;
            }
            return def;
        }

        bool enabled = false;
        var et = tok.SelectToken("enabled") ?? tok.SelectToken("Enabled");
        if(et != null)
            enabled = et.Type == JTokenType.Boolean ? et.Value<bool>() : bool.TryParse(et.ToString(), out var b) && b;

        return new AuxPowConfig
        {
            Enabled = enabled,
            Coin = S("coin", "Coin"),
            RpcUrl = S("rpcUrl", "RpcUrl", "rpcURL", "RpcURL"),
            RpcUser = S("rpcUser", "RpcUser"),
            RpcPassword = S("rpcPassword", "RpcPassword"),
            RewardAddress = S("rewardAddress", "RewardAddress"),
            ChainId = I(1, "chainId", "ChainId"),
            ChainMerkleNonce = I(0, "chainMerkleNonce", "ChainMerkleNonce"),
            StartupWaitSeconds = tok.SelectToken("startupWaitSeconds") is { Type: not JTokenType.Null } sw &&
                int.TryParse(sw.ToString(), out var swv) ? swv : null,
            FbFirstPayouts = (tok.SelectToken("fbFirstPayouts") ?? tok.SelectToken("FbFirstPayouts"))
                ?.ToObject<FbFirstPayoutConfig>(),
        };
    }
    catch
    {
        return null;
    }
}


    protected override object[] GetBlockTemplateParams()
    {
        var result = base.GetBlockTemplateParams();

        if(coin.HasMWEB)
        {
            result = new object[]
            {
                new
                {
                    rules = new[] {"segwit", "mweb"},
                }
            };
        }

        if(coin.Digidollar)
        {
            result = new object[]
            {
                new
                {
                    rules = new[] {"segwit", "digidollar-oracle"},
                }
            };
        }

        if(coin.BlockTemplateRpcExtraParams != null)
        {
            if(coin.BlockTemplateRpcExtraParams.Type == JTokenType.Array)
                result = result.Concat(coin.BlockTemplateRpcExtraParams.ToObject<object[]>() ?? Array.Empty<object>()).ToArray();
            else
                result = result.Concat(new []{ coin.BlockTemplateRpcExtraParams.ToObject<object>()}).ToArray();
        }

        return result;
    }

    protected override async Task EnsureDaemonsSynchedAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));

        var syncPendingNotificationShown = false;

        do
        {
            var response = await rpc.ExecuteAsync<BlockTemplate>(logger,
                BitcoinCommands.GetBlockTemplate, ct, GetBlockTemplateParams());

            var isSynched = response.Error == null;

            if(isSynched)
            {
                logger.Info(() => "All daemons synched with blockchain");
                break;
            }
            else
            {
                logger.Debug(() => $"Daemon reports error: {response.Error?.Message}");
            }

            if(!syncPendingNotificationShown)
            {
                logger.Info(() => "Daemon is still syncing with network. Manager will be started once synced.");
                syncPendingNotificationShown = true;
            }

            await ShowDaemonSyncProgressAsync(ct);
        } while(await timer.WaitForNextTickAsync(ct));
    }

    protected async Task<RpcResponse<BlockTemplate>> GetBlockTemplateAsync(CancellationToken ct)
    {
        var result = await rpc.ExecuteAsync<BlockTemplate>(logger,
            BitcoinCommands.GetBlockTemplate, ct, extraPoolConfig?.GBTArgs ?? (object) GetBlockTemplateParams());

        return result;
    }

    protected RpcResponse<BlockTemplate> GetBlockTemplateFromJson(string json)
    {
        var result = JsonConvert.DeserializeObject<JsonRpcResponse>(json);

        return new RpcResponse<BlockTemplate>(result!.ResultAs<BlockTemplate>());
    }

    private BitcoinJob CreateJob()
    {
        switch(coin.Symbol)
        {
            case "ADVC":
                return new AdventurecoinJob();
        }

        return new();
    }


    private bool AuxPowEnabled => auxPowConfig?.Enabled == true;

    private void ValidateAuxPowConfiguration()
    {
        if(auxPowConfig?.Enabled != true)
            return;

        if(string.IsNullOrWhiteSpace(auxPowConfig.Coin) ||
            string.IsNullOrWhiteSpace(auxPowConfig.RpcUrl) ||
            string.IsNullOrWhiteSpace(auxPowConfig.RpcUser) ||
            string.IsNullOrWhiteSpace(auxPowConfig.RpcPassword) ||
            string.IsNullOrWhiteSpace(auxPowConfig.RewardAddress) || auxPowConfig.ChainId <= 0)
            throw new PoolStartupException(
                $"Pool {poolConfig.Id}: enabled AuxPoW requires coin, RPC URL, credentials, reward address, and positive chain id",
                poolConfig.Id);
    }

    private async Task<AuxPowBlockTemplate> CreateAuxPowBlockAsync(CancellationToken ct)
    {
        if(!AuxPowEnabled)
            return null;

        var result = await ExecuteAuxPowRpcAsync<JObject>("createauxblock", new object[] { auxPowConfig.RewardAddress }, ct);
        if(result == null)
            return null;

        var hash = result.Value<string>("hash");
        var target = result.Value<string>("_target") ?? result.Value<string>("target");
        if(string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(target))
            return null;
        var chainId = result.Value<int?>("chainid") ?? 0;
        if(!AuxPowRecoveryPolicy.IsTemplateChainIdValid(chainId, auxPowConfig.ChainId))
            throw new InvalidOperationException(
                $"AuxPoW child template chain id {chainId} does not match configured chain id {auxPowConfig.ChainId}");

        return new AuxPowBlockTemplate
        {
            Hash = hash,
            Target = target,
            Height = result.Value<int?>("height") ?? 0,
            ChainId = chainId,
            CoinbaseValue = result.Value<long?>("coinbasevalue") ?? 0,
        };
    }

    private async Task<bool?> SubmitAuxPowBlockAsync(string auxBlockHash, string auxPowHex, CancellationToken ct)
    {
        if(!AuxPowEnabled || string.IsNullOrEmpty(auxBlockHash) || string.IsNullOrEmpty(auxPowHex))
            return null;

        return await ExecuteAuxPowRpcAsync<bool?>("submitauxblock", new object[] { auxBlockHash, auxPowHex }, ct);
    }

    private async Task<bool?> IsAuxPowBlockKnownAsync(string blockHash, CancellationToken ct)
    {
        try
        {
            var payload = JsonConvert.SerializeObject(new
            {
                jsonrpc = "1.0",
                id = $"miningcore-{poolConfig?.Id ?? "pool"}-getblockheader",
                method = "getblockheader",
                @params = new object[] { blockHash, false },
            });
            using var request = new HttpRequestMessage(HttpMethod.Post, auxPowConfig.RpcUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            var auth = Convert.ToBase64String(Encoding.ASCII.GetBytes(
                $"{auxPowConfig.RpcUser}:{auxPowConfig.RpcPassword}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);
            using var response = await auxPowHttpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return AuxPowRecoveryPolicy.ParseBlockKnownResponse(response.StatusCode, body);
        }
        catch(OperationCanceledException)
        {
            throw;
        }
        catch(Exception ex)
        {
            logger.Warn(ex, () => $"AuxPoW getblockheader failed for {blockHash}");
            return null;
        }
    }

    private async Task RecoverAuxPowCandidatesAsync(CancellationToken ct)
    {
        while(!ct.IsCancellationRequested)
        {
            AuxPowCandidate[] candidates;
            using(var con = await cf.OpenConnectionAsync())
                candidates = await auxPowCandidateRepository.ClaimRecoverableAsync(con, poolConfig.Id,
                    parentNetworkId, parentDaemonId, auxPowConfig.Coin.Trim().ToLowerInvariant(),
                    auxPowConfig.ChainId, auxPowNetworkId, auxPowDaemonId, auxPowRecoveryClaimOwner,
                    TimeSpan.FromMinutes(1),
                    auxPowCandidateSubmitter.ClaimLease, ct);

            if(candidates.Length == 0)
                return;

            var candidate = candidates[0];
            try
            {
                var status = await auxPowCandidateSubmitter.RecoverAsync(candidate,
                    IsAuxPowBlockKnownAsync, auxPowRecoveryClaimOwner, ct);
                logger.Info(() => $"AuxPoW recovery {candidate.BlockHash}: {status}");
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested)
            {
                throw;
            }
            catch(Exception ex)
            {
                logger.Warn(ex, () => $"AuxPoW recovery failed for {candidate.BlockHash}");
            }
        }
    }

    private async Task RunAuxPowRecoveryLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while(!ct.IsCancellationRequested)
        {
            try
            {
                await RecoverAuxPowCandidatesAsync(ct);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested)
            {
                return;
            }
            catch(Exception ex)
            {
                logger.Warn(ex, () => "AuxPoW candidate recovery cycle failed");
            }

            try
            {
                if(!await timer.WaitForNextTickAsync(ct))
                    return;
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task<T> ExecuteAuxPowRpcAsync<T>(string method, object[] parameters, CancellationToken ct)
    {
        try
        {
            var payload = JsonConvert.SerializeObject(new
            {
                jsonrpc = "1.0",
                id = $"miningcore-{poolConfig?.Id ?? "pool"}-{method}",
                method,
                @params = parameters ?? Array.Empty<object>(),
            });

            using var request = new HttpRequestMessage(HttpMethod.Post, auxPowConfig.RpcUrl);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            var auth = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{auxPowConfig.RpcUser}:{auxPowConfig.RpcPassword}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", auth);

            using var response = await auxPowHttpClient.SendAsync(request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            if(!response.IsSuccessStatusCode)
            {
                logger.Warn(() => $"AuxPoW RPC {method} HTTP {(int) response.StatusCode}: {json}");
                return default;
            }

            var rpcResponse = JObject.Parse(json);
            var error = rpcResponse["error"];
            if(error != null && error.Type != JTokenType.Null)
            {
                logger.Warn(() => $"AuxPoW RPC {method} error: {error}");
                return default;
            }

            return rpcResponse["result"] != null ? rpcResponse["result"].ToObject<T>() : default;
        }
        catch(OperationCanceledException)
        {
            throw;
        }
        catch(Exception ex)
        {
            logger.Warn(ex, () => $"AuxPoW RPC {method} failed");
            return default;
        }
    }

    protected override void PostChainIdentifyConfigure()
    {
        base.PostChainIdentifyConfigure();

        if(poolConfig.EnableInternalStratum == true && coin.HeaderHasherValue is IHashAlgorithmInit hashInit)
        {
            if(!hashInit.DigestInit(poolConfig))
                logger.Error(()=> $"{hashInit.GetType().Name} initialization failed");
        }
    }

    protected override async Task PostStartInitAsync(CancellationToken ct)
    {
        await base.PostStartInitAsync(ct);

        if(AuxPowRecoveryPolicy.UsesDurableLedger(AuxPowEnabled))
        {
            if(!await auxPowCandidateSubmitter.IsReadyAsync(ct))
                throw new PoolStartupException(
                    $"Pool {poolConfig.Id}: durable AuxPoW candidate persistence is unavailable",
                    poolConfig.Id);

            AuxPowBlockTemplate startupTemplate = null;
            var maxWait = AuxPowStartupRetry.EffectiveMaxWait(auxPowConfig.StartupWaitSeconds);
            var notReady = await AuxPowStartupRetry.WaitUntilReadyAsync(
                async (_, token) =>
                {
                    startupTemplate = null;
                    return await ProbeAuxPowStartupAsync(t => startupTemplate = t, token);
                },
                AuxPowStartupRetry.DefaultInterval, maxWait, Task.Delay, () => clock.Now,
                (attempt, reason, waited) => logger.Warn(() =>
                    $"AuxPoW {auxPowConfig.Coin ?? "aux"} child not ready yet ({reason}); attempt {attempt}, " +
                    $"waiting {waited.TotalMinutes:0.#}/{maxWait.TotalMinutes:0.#} min before giving up"),
                ct);

            if(notReady != null)
                throw new PoolStartupException(
                    $"Pool {poolConfig.Id}: AuxPoW child not ready after {maxWait.TotalMinutes:0.#} min: {notReady}",
                    poolConfig.Id);

            currentAuxPowTemplate = startupTemplate;

            _ = Task.Run(() => RunAuxPowRecoveryLoopAsync(ct), CancellationToken.None);
        }
    }

    /// <summary>
    /// One AuxPoW startup probe. Returns null when the child is ready, a reason string for transient
    /// conditions (daemon unreachable, loading, wallet not loaded yet) and throws for hard failures.
    /// </summary>
    private async Task<string> ProbeAuxPowStartupAsync(Action<AuxPowBlockTemplate> setTemplate, CancellationToken ct)
    {
        var template = await CreateAuxPowBlockAsync(ct);   // chain-id mismatch throws (hard failure)
        if(template == null)
            return "createauxblock returned no template";

        var networkId = await ExecuteAuxPowRpcAsync<string>("getblockhash", new object[] { 0 }, ct);
        if(string.IsNullOrWhiteSpace(networkId))
            return "child getblockhash(0) unavailable";

        var parentNetworkResponse = await rpc.ExecuteAsync<string>(logger, "getblockhash", ct, new object[] { 0 });
        if(parentNetworkResponse.Error != null || string.IsNullOrWhiteSpace(parentNetworkResponse.Response))
            return "parent getblockhash(0) unavailable";

        try
        {
            auxPowNetworkId = AuxPowRecoveryPolicy.NormalizeNetworkId(networkId);
            auxPowDaemonId = AuxPowRecoveryPolicy.NormalizeDaemonId(auxPowConfig.RpcUrl);
            parentNetworkId = AuxPowRecoveryPolicy.NormalizeIdentityHash(parentNetworkResponse.Response,
                "parent network");
            parentDaemonId = AuxPowRecoveryPolicy.CreateDaemonSetId(poolConfig.Daemons.Select(daemon =>
            {
                var builder = new UriBuilder(daemon.Ssl ? Uri.UriSchemeHttps : Uri.UriSchemeHttp,
                    daemon.Host, daemon.Port)
                {
                    Path = daemon.HttpPath?.Trim('/') ?? string.Empty,
                };
                return builder.Uri.AbsoluteUri;
            }));
        }
        catch(InvalidOperationException ex)
        {
            throw new PoolStartupException(
                $"Pool {poolConfig.Id}: AuxPoW child-network genesis probe failed: {ex.Message}",
                poolConfig.Id);
        }

        if(FbPayoutRoutingConfigured)
        {
            var payoutAddress = await ExecuteAuxPowRpcAsync<AddressInfo>("getaddressinfo",
                new object[] { auxPowConfig.RewardAddress }, ct);
            var payoutWallet = await ExecuteAuxPowRpcAsync<BitcoinWalletInfo>("getwalletinfo",
                Array.Empty<object>(), ct);
            if(payoutAddress == null || payoutWallet == null)
                return "FB payout wallet not loaded yet";

            try
            {
                _ = PayoutSideEffectIdentityPolicy.Create(auxPowNetworkId, auxPowDaemonId,
                    auxPowConfig.RewardAddress, payoutAddress, payoutWallet);
            }
            catch(Exception ex)
            {
                throw new PoolStartupException(
                    $"Pool {poolConfig.Id}: FB payout wallet ownership probe failed: {ex.Message}",
                    poolConfig.Id);
            }
        }

        var known = await IsAuxPowBlockKnownAsync(template.Hash, ct);
        if(known == null)
            return "getblockheader probe inconclusive";
        if(!AuxPowRecoveryPolicy.IsRpcStartupProbeReady(true, known))
            throw new PoolStartupException(
                $"Pool {poolConfig.Id}: AuxPoW createauxblock/getblockheader startup probe failed",
                poolConfig.Id);

        setTemplate(template);
        return null;
    }

    protected override async Task<(bool IsNew, bool Force)> UpdateJob(CancellationToken ct, bool forceUpdate, string via = null, string json = null)
    {
        try
        {
            if(forceUpdate)
                lastJobRebroadcast = clock.Now;

            var response = string.IsNullOrEmpty(json) ?
                await GetBlockTemplateAsync(ct) :
                GetBlockTemplateFromJson(json);

            // may happen if daemon is currently not connected to peers
            if(response.Error != null)
            {
                logger.Warn(() => $"Unable to update job. Daemon responded with: {response.Error.Message} Code {response.Error.Code}");
                return (false, forceUpdate);
            }

            var blockTemplate = response.Response;
            var job = currentJob;

            var isNew = job == null ||
                (blockTemplate != null &&
                    (job.BlockTemplate?.PreviousBlockhash != blockTemplate.PreviousBlockhash ||
                        blockTemplate.Height > job.BlockTemplate?.Height));

            if(isNew)
                messageBus.NotifyChainHeight(poolConfig.Id, blockTemplate.Height, poolConfig.Template);

            if(isNew || forceUpdate)
            {
                job = CreateJob();

                AuxPowBlockTemplate auxTemplate = null;
                if(AuxPowEnabled)
                {
                    auxTemplate = await CreateAuxPowBlockAsync(ct);
                    if(auxTemplate != null)
                    {
                        currentAuxPowTemplate = auxTemplate;
                        job.SetAuxPowTemplate(auxTemplate.Hash, auxTemplate.Target, auxPowConfig.ChainMerkleNonce,
                            auxTemplate.CoinbaseValue);
                    }
                }

                job.Init(blockTemplate, NextJobId(),
                    poolConfig, extraPoolConfig, clusterConfig, clock, poolAddressDestination, network, isPoS,
                    ShareMultiplier, coin.CoinbaseHasherValue, coin.HeaderHasherValue,
                    !isPoS ? coin.BlockHasherValue : coin.PoSBlockHasherValue ?? coin.BlockHasherValue);

                if(AuxPowEnabled)
                {
                    if(auxTemplate != null)
                        logger.Info(() => $"AuxPoW {auxPowConfig.Coin ?? "aux"} template height {auxTemplate.Height} hash {auxTemplate.Hash}");
                    else
                        logger.Warn(() => $"AuxPoW {auxPowConfig.Coin ?? "aux"} enabled but no aux template available");
                }

                if(isNew)
                {
                    if(via != null)
                        logger.Info(() => $"Detected new block {blockTemplate.Height} [{via}]");
                    else
                        logger.Info(() => $"Detected new block {blockTemplate.Height}");

                    // update stats
                    BlockchainStats.LastNetworkBlockTime = clock.Now;
                    BlockchainStats.BlockHeight = blockTemplate.Height;
                    BlockchainStats.NetworkDifficulty = job.Difficulty;
                    BlockchainStats.NextNetworkTarget = blockTemplate.Target;
                    BlockchainStats.NextNetworkBits = blockTemplate.Bits;
                }

                else
                {
                    if(via != null)
                        logger.Debug(() => $"Template update {blockTemplate?.Height} [{via}]");
                    else
                        logger.Debug(() => $"Template update {blockTemplate?.Height}");
                }

                currentJob = job;
            }

            return (isNew, forceUpdate);
        }

        catch(OperationCanceledException)
        {
            // ignored
        }

        catch(Exception ex)
        {
            logger.Error(ex, () => $"Error during {nameof(UpdateJob)}");
        }

        return (false, forceUpdate);
    }

    protected override object GetJobParamsForStratum(bool isNew)
    {
        var job = currentJob;
        return job?.GetJobParams(isNew);
    }

    public override BitcoinJob GetJobForStratum()
    {
        var job = currentJob;
        return job;
    }

    #region API-Surface

    public override void Configure(PoolConfig pc, ClusterConfig cc)
    {
        coin = pc.Template.As<BitcoinTemplate>();
        mflexEnabled = ReadMflexEnabled(pc.Extra);
        extraPoolConfig = pc.Extra.SafeExtensionDataAs<BitcoinPoolConfigExtra>();
        auxPowConfig = ReadAuxPowConfig(pc.Extra) ?? extraPoolConfig?.AuxPow;
        ValidateAuxPowConfiguration();
        extraPoolPaymentProcessingConfig = pc.PaymentProcessing?.Extra?.SafeExtensionDataAs<BitcoinPoolPaymentProcessingConfigExtra>();

        if(extraPoolConfig?.MaxActiveJobs.HasValue == true)
            maxActiveJobs = extraPoolConfig.MaxActiveJobs.Value;

        hasLegacyDaemon = extraPoolConfig?.HasLegacyDaemon == true;

        base.Configure(pc, cc);
    }

    public virtual object[] GetSubscriberData(StratumConnection worker)
    {
        Contract.RequiresNonNull(worker);

        var context = worker.ContextAs<BitcoinWorkerContext>();

        // assign unique ExtraNonce1 to worker (miner)
        context.ExtraNonce1 = extraNonceProvider.Next();

        // setup response data
        var responseData = new object[]
        {
            context.ExtraNonce1,
            BitcoinConstants.ExtranoncePlaceHolderLength - ExtranonceBytes,
        };

        return responseData;
    }

    public virtual async ValueTask<Share> SubmitShareAsync(StratumConnection worker, object submission,
        CancellationToken ct)
    {
        Contract.RequiresNonNull(worker);
        Contract.RequiresNonNull(submission);

        if(submission is not object[] submitParams)
            throw new StratumException(StratumError.Other, "invalid params");

        var context = worker.ContextAs<BitcoinWorkerContext>();

        // extract params
        var workerValue = (submitParams[0] as string)?.Trim();
        var jobId = submitParams[1] as string;
        var extraNonce2 = submitParams[2] as string;
        var nTime = submitParams[3] as string;
        var nonce = submitParams[4] as string;
        var versionBits = context.VersionRollingMask.HasValue ? submitParams[5] as string : null;

        if(string.IsNullOrEmpty(workerValue))
            throw new StratumException(StratumError.Other, "missing or invalid workername");

        BitcoinJob job;

        lock(context)
        {
            job = context.GetJob(jobId);
        }

        if(job == null)
            throw new StratumException(StratumError.JobNotFound, "job not found");

        // validate & process
        var (share, blockHex, auxPowHex, auxBlockHash) = job.ProcessShare(worker, extraNonce2, nTime, nonce, versionBits);

        // enrich share with common data
        share.PoolId = poolConfig.Id;
        share.IpAddress = worker.RemoteEndpoint.Address.ToString();
        share.Miner = context.Miner;
        share.Worker = context.Worker;
        share.UserAgent = context.UserAgent;
        share.Source = clusterConfig.ClusterName;
        share.Created = clock.Now;

        AuxPowCandidate auxPowCandidate = null;
        Task<AuxPowCandidatePrepareResult> auxPowPrepareTask = null;
        var auxPowPrepareResult = AuxPowCandidatePrepareResult.ExistingUnknown;

        // Start persisting the immutable child-chain intent before any parent-chain RPC.
        // The durable-intent barrier below must complete successfully before either the
        // parent or child submission RPC is permitted.
        if(!string.IsNullOrEmpty(auxPowHex) && !string.IsNullOrEmpty(auxBlockHash))
        {
            auxPowCandidate = AuxPowRecoveryPolicy.CreateCandidate(poolConfig.Id, parentNetworkId,
                parentDaemonId, auxPowConfig.Coin, auxPowConfig.ChainId, auxPowNetworkId,
                auxPowDaemonId, auxBlockHash,
                share.BlockHash, auxPowHex, job.AuxPowCoinbaseValue,
                job.RewardSnapshot ?? context.RewardSnapshot, FbPayoutRoutingConfigured, clock.Now);
            auxPowPrepareTask = auxPowCandidateSubmitter.PrepareAsync(auxPowCandidate, auxPowHex, ct);
        }

        // if block candidate, submit & check if accepted by network
        if(share.IsBlockCandidate)
        {
            logger.Info(() => $"Submitting block {share.BlockHeight} [{share.BlockHash}]");

            var acceptResponse = auxPowPrepareTask != null
                ? await ExecuteParentRpcAfterDurableIntentAsync(auxPowPrepareTask,
                    () => SubmitBlockAsync(share, blockHex, ct))
                : await SubmitBlockAsync(share, blockHex, ct);

            // is it still a block candidate?
            share.IsBlockCandidate = acceptResponse.Accepted;

            if(share.IsBlockCandidate)
            {
                logger.Info(() => $"Daemon accepted block {share.BlockHeight} [{share.BlockHash}] submitted by {context.Miner}");

                OnBlockFound();

                // persist the coinbase transaction-hash to allow the payment processor
                // to verify later on that the pool has received the reward for the block
                share.TransactionConfirmationData = acceptResponse.CoinbaseTx;
            }

            else
            {
                // clear fields that no longer apply
                share.TransactionConfirmationData = null;
            }
        }

        // Observe the prepare result even when this share did not meet the parent target.
        // Any preparation failure propagates before a child-chain RPC can be attempted.
        if(auxPowPrepareTask != null)
            auxPowPrepareResult = await auxPowPrepareTask;

        // The immutable intent is durable. The parent, when eligible, was submitted first;
        // only now may the child-chain RPC run.
        if(auxPowCandidate != null)
        {
            try
            {
                logger.Info(() => $"Submitting AuxPoW {auxPowConfig?.Coin ?? "aux"} block candidate {auxBlockHash} from parent share {share.BlockHash}");
                var status = auxPowPrepareResult switch
                {
                    AuxPowCandidatePrepareResult.Inserted or AuxPowCandidatePrepareResult.ExistingPrepared =>
                        await auxPowCandidateSubmitter.SubmitPreparedAsync(auxPowCandidate, SubmitAuxPowBlockAsync,
                            IsAuxPowBlockKnownAsync, auxPowHex, ct),
                    AuxPowCandidatePrepareResult.ExistingAccepted => AuxPowCandidateStatus.Accepted,
                    AuxPowCandidatePrepareResult.ExistingRejected => AuxPowCandidateStatus.Rejected,
                    AuxPowCandidatePrepareResult.ExistingUnknown => AuxPowCandidateStatus.Unknown,
                    _ => throw new InvalidOperationException($"Unexpected AuxPoW prepare result {auxPowPrepareResult}"),
                };

                if(status == AuxPowCandidateStatus.Accepted)
                {
                    logger.Info(() => $"AuxPoW {auxPowConfig?.Coin ?? "aux"} accepted block {auxBlockHash} submitted by {context.Miner}");
                    currentAuxPowTemplate = null;
                }
                else if(status == AuxPowCandidateStatus.Rejected)
                    logger.Warn(() => $"AuxPoW {auxPowConfig?.Coin ?? "aux"} rejected block candidate {auxBlockHash}");
                else
                    logger.Warn(() => $"AuxPoW {auxPowConfig?.Coin ?? "aux"} submission status unknown for {auxBlockHash}");
            }
            catch(Exception ex)
            {
                logger.Error(ex, () =>
                    $"AuxPoW {auxPowConfig?.Coin ?? "aux"} processing failed after parent share {share.BlockHash}; parent result remains authoritative");
            }
        }

        return share;
    }

    internal static async Task<TResult> ExecuteParentRpcAfterDurableIntentAsync<TResult>(Task durableIntentTask,
        Func<Task<TResult>> parentRpcAsync)
    {
        await durableIntentTask;
        return await parentRpcAsync();
    }

    public double ShareMultiplier => coin.ShareMultiplier;

    #endregion // API-Surface

public async Task<long?> TryGetPolAllowedTagSubsidyAsync(string tagHex, int height, CancellationToken ct)
{
    if(!mflexEnabled || string.IsNullOrEmpty(tagHex))
        return null;

    try
    {
        var resp = await rpc.ExecuteAsync<JObject>(logger, "getpolallowedtag", ct,
            new object[] { tagHex, height.ToString(CultureInfo.InvariantCulture) });

        // Some daemons accept height only as a numeric RPC argument
        if(resp.Error != null)
        {
            resp = await rpc.ExecuteAsync<JObject>(logger, "getpolallowedtag", ct,
                new object[] { tagHex, height });
        }

        if(resp.Error != null || resp.Response == null)
            return null;

        if(resp.Response["allowed_subsidy"] != null)
            return resp.Response["allowed_subsidy"]!.Value<long>();

        if(resp.Response["allowed_subsidy_sats"] != null)
            return resp.Response["allowed_subsidy_sats"]!.Value<long>();
    }
    catch
    {
        // ignored
    }

    return null;
}

// FB finder routing is independent of Multiflex PoL: any Bitcoin-family SOLO parent pool with an
// explicitly enabled fbFirstPayouts AuxPoW block routes FB rewards (DGB+FB, BTC+FB, MFLEX+FB).
public bool FbPayoutRoutingConfigured => AuxPowEnabled &&
    (auxPowConfig?.FbFirstPayouts?.Enabled == true || fbRuntimeActivation.IsEnabled(poolConfig?.Id));

public string ParentTreasuryAddress =>
    auxPowConfig?.FbFirstPayouts?.ParentRewardAddress ?? poolConfig?.Address;

public Task<bool> IsAuxPowCandidatePersistenceReadyAsync(CancellationToken ct) =>
    auxPowCandidateSubmitter.IsReadyAsync(ct);

public async Task<bool> ValidateAuxAddressAsync(string address, CancellationToken ct)
{
    if(!AuxPowEnabled || string.IsNullOrWhiteSpace(address))
        return false;

    var result = await ExecuteAuxPowRpcAsync<JObject>("validateaddress", new object[] { address }, ct);
    return result?.Value<bool?>("isvalid") == true;
}


    private class AuxPowBlockTemplate
    {
        public string Hash { get; set; }
        public string Target { get; set; }
        public int Height { get; set; }
        public int ChainId { get; set; }
        public long CoinbaseValue { get; set; }
    }

}

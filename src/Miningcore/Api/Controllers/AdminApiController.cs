using Autofac;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Extensions;
using Miningcore.Mining;
using Miningcore.Persistence.Repositories;
using Miningcore.Util;
using System.Collections.Concurrent;
using System.Net;
using NLog;
using NLog.Targets;

namespace Miningcore.Api.Controllers;

[Route("api/admin")]
[ApiController]
[AutoValidateAntiforgeryToken]
public class AdminApiController : ApiControllerBase
{
    public const string AntiforgeryCookieName = "Miningcore-Antiforgery";

    public AdminApiController(IComponentContext ctx) : base(ctx)
    {
        gcStats = ctx.Resolve<Responses.AdminGcStats>();
        minerRepo = ctx.Resolve<IMinerRepository>();
        pools = ctx.Resolve<ConcurrentDictionary<string, IMiningPool>>();
        paymentsRepo = ctx.Resolve<IPaymentRepository>();
        balanceRepo = ctx.Resolve<IBalanceRepository>();
        antiforgery = ctx.Resolve<IAntiforgery>();
        fbRuntimeActivation = ctx.Resolve<FbRuntimeActivationState>();
    }

    private readonly IPaymentRepository paymentsRepo;
    private readonly IBalanceRepository balanceRepo;
    private readonly IMinerRepository minerRepo;
    private readonly ConcurrentDictionary<string, IMiningPool> pools;
    private readonly IAntiforgery antiforgery;
    private readonly FbRuntimeActivationState fbRuntimeActivation;

    private readonly Responses.AdminGcStats gcStats;

    private static readonly ILogger logger = LogManager.GetCurrentClassLogger();

    #region Actions

    [HttpGet("antiforgery/token")]
    public ActionResult<AntiforgeryTokenBootstrap> GetAntiforgeryToken()
    {
        var tokens = antiforgery.GetTokens(HttpContext);
        if(string.IsNullOrEmpty(tokens.CookieToken) || string.IsNullOrEmpty(tokens.RequestToken))
            throw new InvalidOperationException("Could not create antiforgery bootstrap tokens");

        return new AntiforgeryTokenBootstrap(AntiforgeryCookieName, tokens.CookieToken, tokens.RequestToken);
    }

    [HttpPost("logging/level/{level}")]
    public ActionResult<string> SetLoggingLevel(string level)
    {
        if (string.IsNullOrEmpty(level))
            throw new ApiException("Invalid logging level", HttpStatusCode.BadRequest);

        var logLevel = LogLevel.FromString(level);

        if (logLevel == null)
            throw new ApiException("Invalid logging level", HttpStatusCode.BadRequest);

        logger.Error("Admin update Logging Level this is Error");
        logger.Trace("Admin update Logging Level this is Trace");

        foreach (var rule in LogManager.Configuration.LoggingRules)
        {
            rule.EnableLoggingForLevel(logLevel);
            rule.SetLoggingLevels(logLevel, LogLevel.Fatal); // set minimum logging level
        }

        Target target = LogManager.Configuration.FindTargetByName("console");

        if (target != null)
        {
            var loggingConfig = LogManager.Configuration;

            loggingConfig.AddRule(logLevel, LogLevel.Fatal, target);

            LogManager.Configuration = loggingConfig;
        }

        LogManager.ReconfigExistingLoggers();

        logger.Error("Admin update Logging Level this is Error AFTER");
        logger.Trace("Admin update Logging Level this is Trace AFTER");

        logger.Info($"Logging level set to {level}");
        return "Ok";
    }

    [HttpPost("payment/processing/enable")]
    public ActionResult<string> EnablePoolsPaymentProcessing()
    {
        EnsureGlobalPaymentProcessingEnabled();

        var poolConfigs = pools.Values
            .Where(x => x.Config.Enabled)
            .Select(x => x.Config)
            .ToArray();

        // Validate the complete target set before mutating any runtime state. This
        // preserves the startup payout-safety invariant and avoids partial enablement.
        foreach(var poolConfig in poolConfigs)
            BitcoinPaymentProcessingSafety.ValidateEnabled(poolConfig);

        var poolIdsUpdated = new List<string>();
        foreach(var poolConfig in poolConfigs)
        {
            poolIdsUpdated.Add(poolConfig.Id);
            poolConfig.PaymentProcessing.Enabled = true;
        }

        // Join the poolIdsUpdated into CSV string
        var poolIdsCsv = String.Join(",", poolIdsUpdated);
        logger.Info(()=> $"Enabled payment processing for pool {poolIdsCsv}");

        return poolIdsCsv;
    }

    [HttpPost("payment/processing/disable")]
    public ActionResult<string> DisablePoolsPaymentProcessing()
    {
        var poolIdsUpdated = new List<string>();
        foreach(var pool in pools.Values)
        {
            if(!pool.Config.Enabled)
                continue;

            poolIdsUpdated.Add(pool.Config.Id);
            pool.Config.PaymentProcessing.Enabled = false;
        }

        // Join the poolIdsUpdated into CSV string
        var poolIdsCsv = String.Join(",", poolIdsUpdated);
        logger.Info(()=> $"Disabled payment processing for pool {poolIdsCsv}");

        return poolIdsCsv;
    }

    [HttpPost("payment/processing/{poolId}/enable")]
    public ActionResult<string> EnablePoolPaymentProcessing(string poolId)
    {
        if (string.IsNullOrEmpty(poolId))
            throw new ApiException("Missing pool ID", HttpStatusCode.BadRequest);

        pools.TryGetValue(poolId, out var poolInstance);
        if(poolInstance == null)
            return "-1";

        EnsureGlobalPaymentProcessingEnabled();
        BitcoinPaymentProcessingSafety.ValidateEnabled(poolInstance.Config);
        poolInstance.Config.PaymentProcessing.Enabled = true;
        logger.Info(()=> $"Enabled payment processing for pool {poolId}");
        return "Ok";
    }

    private void EnsureGlobalPaymentProcessingEnabled()
    {
        if(clusterConfig.PaymentProcessing?.Enabled != true)
            throw new ApiException(
                "Cluster payment processing is disabled; enable it in configuration and restart before enabling pool payouts",
                HttpStatusCode.Conflict);
    }

    [HttpPost("payment/processing/{poolId}/disable")]
    public ActionResult<string> DisablePoolPaymentProcessing(string poolId)
    {
        if (string.IsNullOrEmpty(poolId))
            throw new ApiException("Missing pool ID", HttpStatusCode.BadRequest);

        pools.TryGetValue(poolId, out var poolInstance);
        if(poolInstance == null)
            return "-1";

        poolInstance.Config.PaymentProcessing.Enabled = false;
        logger.Info(()=> $"Disabled payment processing for pool {poolId}");
        return "Ok";
    }

    [HttpPost("upgrade/activate-committed-config")]
    public ActionResult<FinalUpgradeActivationResult> ActivateCommittedUpgradeConfiguration(
        [FromBody] CommittedUpgradeActivationRequest request)
    {
        if(request == null)
            throw new ApiException("Missing committed configuration digest", HttpStatusCode.BadRequest);

        try
        {
            var result = FinalUpgradeRuntimeActivator.Apply(clusterConfig, fbRuntimeActivation,
                request.ConfigSha256);
            logger.Info(() => $"Activated committed upgrade payout configuration {result.ConfigSha256}");
            return result;
        }
        catch(ArgumentException ex)
        {
            throw new ApiException(ex.Message, HttpStatusCode.BadRequest);
        }
        catch(InvalidOperationException ex)
        {
            throw new ApiException(ex.Message, HttpStatusCode.Conflict);
        }
    }

    [HttpGet("stats/gc")]
    public ActionResult<Responses.AdminGcStats> GetGcStats()
    {
        gcStats.GcGen0 = GC.CollectionCount(0);
        gcStats.GcGen1 = GC.CollectionCount(1);
        gcStats.GcGen2 = GC.CollectionCount(2);
        gcStats.MemAllocated = FormatUtil.FormatCapacity(GC.GetTotalMemory(false));

        return gcStats;
    }

    [HttpPost("forcegc")]
    public ActionResult<string> ForceGc()
    {
        GC.Collect(2, GCCollectionMode.Forced);
        return "Ok";
    }

    [HttpGet("pools/{poolId}/miners/{address}/getbalance")]
    public async Task<decimal> GetMinerBalanceAsync(string poolId, string address)
    {
        return await cf.Run(con => balanceRepo.GetBalanceAsync(con, poolId, address));
    }

    [HttpGet("pools/{poolId}/miners/{address}/settings")]
    public async Task<Responses.MinerSettings> GetMinerSettingsAsync(string poolId, string address)
    {
        var pool = GetPool(poolId);

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        var result = await cf.Run(con=> minerRepo.GetSettingsAsync(con, null, pool.Id, address));

        if(result == null)
            throw new ApiException("No settings found", HttpStatusCode.NotFound);

        return mapper.Map<Responses.MinerSettings>(result);
    }

    [HttpPost("pools/{poolId}/miners/{address}/settings")]
    public async Task<Responses.MinerSettings> SetMinerSettingsAsync(string poolId, string address,
        [FromBody] Responses.MinerSettings settings)
    {
        var pool = GetPool(poolId);

        if(string.IsNullOrEmpty(address))
            throw new ApiException("Invalid or missing miner address", HttpStatusCode.NotFound);

        if(settings == null)
            throw new ApiException("Invalid or missing settings", HttpStatusCode.BadRequest);

        // map settings
        var mapped = mapper.Map<Persistence.Model.MinerSettings>(settings);

        // clamp limit
        if(pool.PaymentProcessing != null)
            mapped.PaymentThreshold = Math.Max(mapped.PaymentThreshold, pool.PaymentProcessing.MinimumPayment);

        mapped.PoolId = pool.Id;
        mapped.Address = address;

        var result = await cf.RunTx(async (con, tx) =>
        {
            await minerRepo.UpdateSettingsAsync(con, tx, mapped);

            return await minerRepo.GetSettingsAsync(con, tx, mapped.PoolId, mapped.Address);
        });

        logger.Info(()=> $"Updated settings for pool {pool.Id}, miner {address}");

        return mapper.Map<Responses.MinerSettings>(result);
    }

    #endregion // Actions
}

public sealed class CommittedUpgradeActivationRequest
{
    public string ConfigSha256 { get; set; }
}

public sealed record AntiforgeryTokenBootstrap(string CookieName, string CookieToken, string RequestToken);

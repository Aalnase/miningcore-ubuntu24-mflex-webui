using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Miningcore.Api.Controllers;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Payments;
using Xunit;

namespace Miningcore.Tests.Api;

public class AdminApiControllerSecurityTests
{
    public static TheoryData<string> StateChangingActions => new()
    {
        nameof(AdminApiController.SetLoggingLevel),
        nameof(AdminApiController.EnablePoolsPaymentProcessing),
        nameof(AdminApiController.DisablePoolsPaymentProcessing),
        nameof(AdminApiController.EnablePoolPaymentProcessing),
        nameof(AdminApiController.DisablePoolPaymentProcessing),
        nameof(AdminApiController.ActivateCommittedUpgradeConfiguration),
        nameof(AdminApiController.ForceGc),
        nameof(AdminApiController.SetMinerSettingsAsync),
    };

    [Theory]
    [MemberData(nameof(StateChangingActions))]
    public void StateChangingActionsRequirePostAndAntiforgery(string actionName)
    {
        var action = typeof(AdminApiController).GetMethod(actionName);

        Assert.NotNull(action);
        Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>());
        Assert.Null(action.GetCustomAttribute<HttpGetAttribute>());
        Assert.NotNull(typeof(AdminApiController).GetCustomAttribute<AutoValidateAntiforgeryTokenAttribute>());
    }

    [Fact]
    public void AntiforgeryTokenBootstrapIsReadOnly()
    {
        var action = typeof(AdminApiController).GetMethod(nameof(AdminApiController.GetAntiforgeryToken));
        var repositoryRoot = FindRepositoryRoot();
        var controller = File.ReadAllText(Path.Combine(repositoryRoot, "Miningcore", "Api",
            "Controllers", "AdminApiController.cs"));
        var program = File.ReadAllText(Path.Combine(repositoryRoot, "Miningcore", "Program.cs"));

        Assert.NotNull(action);
        Assert.NotNull(action.GetCustomAttribute<HttpGetAttribute>());
        Assert.Null(action.GetCustomAttribute<HttpPostAttribute>());
        Assert.Contains("antiforgery.GetTokens(HttpContext)", controller, StringComparison.Ordinal);
        Assert.DoesNotContain("antiforgery.GetAndStoreTokens(HttpContext)", controller, StringComparison.Ordinal);
        Assert.Contains("options.Cookie.Name = AdminApiController.AntiforgeryCookieName", program,
            StringComparison.Ordinal);
        Assert.Contains("options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest", program,
            StringComparison.Ordinal);
        Assert.Contains("app.UseForwardedHeaders", program, StringComparison.Ordinal);
        Assert.Contains("KnownProxies = { IPAddress.Loopback, IPAddress.IPv6Loopback }", program,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitAntiforgeryTokensValidateOverLoopbackHttpWithoutSettingSecureCookie()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-Miningcore-Antiforgery";
            options.Cookie.Name = AdminApiController.AntiforgeryCookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });
        await using var provider = services.BuildServiceProvider();
        var antiforgery = provider.GetRequiredService<IAntiforgery>();
        var context = new DefaultHttpContext
        {
            RequestServices = provider,
        };
        context.Request.Scheme = "http";

        var tokens = antiforgery.GetTokens(context);

        Assert.NotNull(tokens.CookieToken);
        Assert.NotNull(tokens.RequestToken);
        Assert.False(context.Response.Headers.ContainsKey("Set-Cookie"));
        var validationContext = new DefaultHttpContext
        {
            RequestServices = provider,
        };
        validationContext.Request.Scheme = "http";
        validationContext.Request.Headers.Cookie =
            $"{AdminApiController.AntiforgeryCookieName}={tokens.CookieToken}";
        validationContext.Request.Headers["X-Miningcore-Antiforgery"] = tokens.RequestToken;
        await antiforgery.ValidateRequestAsync(validationContext);
    }

    [Fact]
    public void RuntimePaymentEnableAndPayoutDispatchBothEnforceDurablePayoutSafety()
    {
        var repositoryRoot = FindRepositoryRoot();
        var controller = File.ReadAllText(Path.Combine(repositoryRoot, "Miningcore", "Api",
            "Controllers", "AdminApiController.cs"));
        var payoutManager = File.ReadAllText(Path.Combine(repositoryRoot, "Miningcore", "Payments",
            "PayoutManager.cs"));
        var fbPayoutProcessor = File.ReadAllText(Path.Combine(repositoryRoot, "Miningcore", "Blockchain",
            "Bitcoin", "FbPayoutProcessor.cs"));
        var program = File.ReadAllText(Path.Combine(repositoryRoot, "Miningcore", "Program.cs"));

        Assert.Equal(2, controller.Split("BitcoinPaymentProcessingSafety.ValidateEnabled(",
            StringSplitOptions.None).Length - 1);
        Assert.Equal(2, controller.Split("EnsureGlobalPaymentProcessingEnabled();",
            StringSplitOptions.None).Length - 1);
        Assert.Contains("HttpStatusCode.Conflict", controller, StringComparison.Ordinal);
        Assert.Contains("BitcoinPaymentProcessingSafety.ResolvePayoutHandlerFamily(poolConfig.Template)", payoutManager,
            StringComparison.Ordinal);
        Assert.Contains("BitcoinPaymentProcessingSafety.ValidateEnabled(poolConfig, family);", payoutManager,
            StringComparison.Ordinal);
        Assert.Contains("poolConfig.PaymentProcessing?.Enabled", payoutManager, StringComparison.Ordinal);
        Assert.True(payoutManager.Split("poolConfig.PaymentProcessing?.Enabled != true",
            StringSplitOptions.None).Length - 1 >= 3,
            "Generic payouts must recheck runtime disable before accounting and broadcast boundaries");
        Assert.True(payoutManager.Split("TryAcquireExecutionLease(paymentGeneration, out var ",
            StringSplitOptions.None).Length - 1 >= 2,
            "Generic accounting and payout side effects must hold runtime execution leases");
        Assert.DoesNotContain("Where(x => x.Config.Enabled && x.Config.PaymentProcessing.Enabled)", payoutManager,
            StringComparison.Ordinal);
        Assert.NotNull(typeof(BitcoinPaymentProcessingSafety).GetMethod("ValidateEnabled",
            [typeof(Miningcore.Configuration.PoolConfig)]));
        Assert.Contains("FbPayoutPolicy.IsPaymentProcessingEnabled(context.Pool)", fbPayoutProcessor,
            StringComparison.Ordinal);
        Assert.True(fbPayoutProcessor.Split("TryAcquireExecutionLease(paymentGeneration, out var ",
            StringSplitOptions.None).Length - 1 >= 3,
            "FB credit, completion, and broadcast side effects must hold runtime execution leases");
        Assert.Contains("CreateContexts()", fbPayoutProcessor, StringComparison.Ordinal);
        Assert.DoesNotContain("var contexts = clusterConfig.Pools", fbPayoutProcessor,
            StringComparison.Ordinal);
        Assert.Contains("if(clusterConfig.PaymentProcessing?.Enabled == true)", program,
            StringComparison.Ordinal);
        Assert.DoesNotContain("clusterConfig.Pools.Any(x => x.PaymentProcessing?.Enabled == true)", program,
            StringComparison.Ordinal);
        Assert.NotNull(typeof(PayoutManager));
    }

    [Fact]
    public void CommittedUpgradeActivationIsHashBoundAndDoesNotRestartMiningcore()
    {
        var repositoryRoot = FindRepositoryRoot();
        var controller = File.ReadAllText(Path.Combine(repositoryRoot, "Miningcore", "Api",
            "Controllers", "AdminApiController.cs"));
        var installer = File.ReadAllText(Path.Combine(repositoryRoot, "..", "contrib", "install",
            "install-ubuntu-24.04.sh"));
        var finalization = installer[installer.IndexOf("finalize_committed_upgrade() {", StringComparison.Ordinal)..
            installer.IndexOf("\ncomplete_committed_upgrade() {", StringComparison.Ordinal)];

        Assert.Contains("FinalUpgradeRuntimeActivator.Apply", controller, StringComparison.Ordinal);
        Assert.Contains("Cookie: $cookie_name=$cookie_token", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("-c \"$cookie\"", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("-b \"$cookie\"", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("stop_miningcore_for_upgrade", finalization, StringComparison.Ordinal);
        Assert.Contains("activate_committed_upgrade_config", finalization, StringComparison.Ordinal);
        Assert.True(finalization.IndexOf("publish_final_upgrade_config", StringComparison.Ordinal) <
            finalization.IndexOf("activate_committed_upgrade_config", StringComparison.Ordinal));
        Assert.True(finalization.IndexOf("activate_committed_upgrade_config", StringComparison.Ordinal) <
            finalization.IndexOf("discard_install_journal", StringComparison.Ordinal));
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while(current != null && !File.Exists(Path.Combine(current.FullName, "Miningcore.sln")))
            current = current.Parent;

        return current?.FullName ?? throw new DirectoryNotFoundException("Repository root not found");
    }
}

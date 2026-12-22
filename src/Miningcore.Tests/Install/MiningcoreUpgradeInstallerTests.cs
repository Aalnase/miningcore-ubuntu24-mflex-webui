using System;
using System.IO;
using Xunit;

namespace Miningcore.Tests.Install;

public class MiningcoreUpgradeInstallerTests
{
    [Fact]
    public void UpgradeJournalIsVersionedAndLegacyPostStartRecoveryFailsClosed()
    {
        Assert.Contains("set_transaction_state JOURNAL_FORMAT_VERSION journal-format-version 2", Installer,
            StringComparison.Ordinal);
        Assert.Contains("JOURNAL_FORMAT_VERSION=1", Installer, StringComparison.Ordinal);
        Assert.Contains("legacy_optional_transaction_key", Installer, StringComparison.Ordinal);
        Assert.Contains("Legacy upgrade journal has no pre-start balance snapshot", Installer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void UpgradeHealthWindowIsGloballyFinancialSideEffectFree()
    {
        var installer = Installer;

        Assert.Contains("UPGRADE_BALANCE_SNAPSHOT_SHA256", installer, StringComparison.Ordinal);
        Assert.Contains("capture_balance_snapshot_sha256", installer, StringComparison.Ordinal);
        Assert.Contains("WHERE status IN ('prepared','broadcasting','broadcast','unknown','failed')", installer,
            StringComparison.Ordinal);
        Assert.Contains("FROM payout_outbox WHERE updated >= to_timestamp", installer,
            StringComparison.Ordinal);
        Assert.Contains("FROM payments WHERE created >= to_timestamp", installer,
            StringComparison.Ordinal);
        Assert.Contains("FROM balance_changes WHERE created >= to_timestamp", installer,
            StringComparison.Ordinal);
        Assert.DoesNotContain("poolid IN ('mflex','mflex:fb')", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("poolid='mflex'", installer, StringComparison.Ordinal);
    }

    private static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string Installer = File.ReadAllText(Path.Combine(RepositoryRoot,
        "contrib", "install", "install-ubuntu-24.04.sh"));
    private static readonly string Transformer = File.ReadAllText(Path.Combine(RepositoryRoot,
        "contrib", "install", "transform-miningcore-upgrade-config.py"));

    [Fact]
    public void UpgradeModeUsesExistingDurableTransactionWithoutReprovisioningHost()
    {
        Assert.Contains("--upgrade-miningcore", Installer, StringComparison.Ordinal);
        var upgrade = Section(Installer, "upgrade_miningcore_release()", "main()");

        Assert.Contains("begin_install_transaction", upgrade, StringComparison.Ordinal);
        Assert.Contains("install_upgrade_transaction_inhibitor", upgrade, StringComparison.Ordinal);
        Assert.Contains("commit_install_transaction", upgrade, StringComparison.Ordinal);
        Assert.Contains("complete_committed_upgrade", upgrade, StringComparison.Ordinal);
        Assert.DoesNotContain("install_base_packages", upgrade, StringComparison.Ordinal);
        Assert.DoesNotContain("build_install_multiflexcoin", upgrade, StringComparison.Ordinal);
        Assert.DoesNotContain("configure_firewall_hardening", upgrade, StringComparison.Ordinal);
        Assert.DoesNotContain("install-webui-static", upgrade, StringComparison.Ordinal);
    }

    [Fact]
    public void UpgradePreservesValidatedOperatorSettingsAcrossJournalInitialization()
    {
        var upgrade = Section(Installer, "upgrade_miningcore_release()", "main()");
        var validation = upgrade.IndexOf("validate_upgrade_settings", StringComparison.Ordinal);
        var preserve = upgrade.IndexOf("requested_upgrade_hold_minimum=\"$UPGRADE_HOLD_MINIMUM\"",
            StringComparison.Ordinal);
        var begin = upgrade.IndexOf("\n  begin_install_transaction\n", StringComparison.Ordinal);

        Assert.True(validation >= 0 && preserve > validation && preserve < begin,
            "Validated settings must be copied before begin_install_transaction resets journal globals");
        Assert.Contains("set_transaction_state UPGRADE_HOLD_MINIMUM upgrade-hold-minimum " +
            "\"$requested_upgrade_hold_minimum\"", upgrade, StringComparison.Ordinal);
        Assert.Contains("set_transaction_state UPGRADE_FB_ENABLED upgrade-fb-enabled " +
            "\"$requested_upgrade_fb_enabled\"", upgrade, StringComparison.Ordinal);
    }

    [Fact]
    public void UpgradeHardensManagedConfigParentBeforeTransactionalRendering()
    {
        var upgrade = Section(Installer, "upgrade_miningcore_release()", "main()");
        var begin = upgrade.IndexOf("begin_install_transaction", StringComparison.Ordinal);
        var harden = upgrade.IndexOf("ensure_service_directory /etc/miningcore root miningcore 0750",
            StringComparison.Ordinal);
        var render = upgrade.IndexOf("render_upgrade_miningcore_config", StringComparison.Ordinal);

        Assert.True(begin >= 0 && harden > begin && harden < render,
            "The pre-upgrade directory state must be journaled before its parent is hardened for publication");
    }

    [Fact]
    public void IncompleteRecoveryIsNeverReportedAsSuccess()
    {
        var rollback = Section(Installer, "rollback_install_transaction()", "publish_install_start_pending()");
        var failed = Section(rollback, "if [[ \"$rollback_failed\" == true ]]", "else");

        Assert.Contains("[[ \"$status\" == 0 ]] && status=1", failed, StringComparison.Ordinal);
    }

    [Fact]
    public void UpgradePinsArtifactSourceCommitManifestAndLiveConfigBeforeJournal()
    {
        var upgrade = Section(Installer, "upgrade_miningcore_release()", "main()");
        var validation = Section(Installer, "validate_upgrade_settings()",
            "stage_reviewed_miningcore_candidate()");

        Assert.Contains("EXPECTED_UPGRADE_SOURCE_SHA256", validation, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_UPGRADE_SOURCE_HEAD", validation, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_UPGRADE_MANIFEST_SHA256", validation, StringComparison.Ordinal);
        Assert.Contains("EXPECTED_UPGRADE_CONFIG_SHA256", validation, StringComparison.Ordinal);
        Assert.Contains("validate_reviewed_miningcore_candidate", validation, StringComparison.Ordinal);
        Assert.True(upgrade.IndexOf("validate_upgrade_settings", StringComparison.Ordinal) <
            upgrade.IndexOf("begin_install_transaction", StringComparison.Ordinal));
    }

    [Fact]
    public void MiningcoreReleasePayloadIsReadableByTheUnprivilegedService()
    {
        var build = Section(Installer, "build_install_miningcore()",
            "build_install_multiflexcoin()");
        var staging = Section(Installer, "stage_reviewed_miningcore_candidate()",
            "render_upgrade_miningcore_config()");
        var validation = Section(Installer, "validate_reviewed_miningcore_candidate()",
            "validate_upgrade_settings()");

        Assert.Contains("normalize_miningcore_release_permissions \"$release_dir\"", build,
            StringComparison.Ordinal);
        Assert.Contains("normalize_miningcore_release_permissions \"$release_dir\"", staging,
            StringComparison.Ordinal);
        Assert.Contains("expected_mode = 0o755 if entry.name == 'Miningcore' else 0o644", validation,
            StringComparison.Ordinal);
        Assert.Contains("stat.S_IMODE(st.st_mode) != expected_mode", validation,
            StringComparison.Ordinal);
    }

    [Fact]
    public void UpgradeRecoveryDistinguishesActiveRollbackFromCommittedForwardRecovery()
    {
        Assert.Contains("TRANSACTION_MODE transaction-mode install", Installer, StringComparison.Ordinal);
        Assert.Contains("set_transaction_state TRANSACTION_MODE transaction-mode upgrade", Installer,
            StringComparison.Ordinal);
        Assert.Contains("complete_committed_upgrade", Installer, StringComparison.Ordinal);
        Assert.Contains("release-validated", Installer, StringComparison.Ordinal);

        var recovery = Section(Installer, "resume_committed_install()", "print_summary()");
        Assert.Contains("$TRANSACTION_MODE", recovery, StringComparison.Ordinal);
        Assert.Contains("complete_committed_upgrade", recovery, StringComparison.Ordinal);
    }

    [Fact]
    public void UpgradeConfigTransformationIsAllowlistedAndHoldsUnreviewedPayoutPaths()
    {
        var transform = Section(Installer, "render_upgrade_miningcore_config()",
            "upgrade_postgres_schema()");

        Assert.Contains("EXPECTED_UPGRADE_CONFIG_SHA256", transform, StringComparison.Ordinal);
        Assert.Contains("transform-miningcore-upgrade-config.py", transform, StringComparison.Ordinal);
        Assert.Contains("payoutOutboxEnabled", Transformer, StringComparison.Ordinal);
        Assert.Contains("minimumPayment", Transformer, StringComparison.Ordinal);
        Assert.Contains("paymentProcessing", Transformer, StringComparison.Ordinal);
        Assert.Contains("changed_paths", Transformer, StringComparison.Ordinal);
        Assert.Contains("allowed_paths", Transformer, StringComparison.Ordinal);
        Assert.Contains("unexpected configuration mutation", Transformer, StringComparison.Ordinal);
    }

    [Fact]
    public void PostCommitUpgradeHealthFailureReinstallsInhibitorAndStopsMiningcore()
    {
        var completion = Section(Installer, "complete_committed_upgrade()",
            "upgrade_miningcore_release()");
        var failure = Section(Installer, "fail_committed_upgrade_health()",
            "complete_committed_upgrade()");
        var finalization = Section(Installer, "finalize_committed_upgrade()",
            "complete_committed_upgrade()");

        Assert.Contains("trap 'fail_committed_upgrade_health $?' ERR INT TERM", completion,
            StringComparison.Ordinal);
        Assert.True(completion.IndexOf("trap 'fail_committed_upgrade_health", StringComparison.Ordinal) <
            completion.IndexOf("remove_install_start_pending", StringComparison.Ordinal));
        Assert.Contains("publish_install_start_pending", failure, StringComparison.Ordinal);
        Assert.Contains("systemctl daemon-reload", failure, StringComparison.Ordinal);
        Assert.Contains("systemctl stop miningcore", failure, StringComparison.Ordinal);
        Assert.Contains("record_transaction_state phase committed-start-pending", failure,
            StringComparison.Ordinal);
        Assert.True(finalization.IndexOf("discard_install_journal", StringComparison.Ordinal) <
            finalization.IndexOf("trap - ERR INT TERM", StringComparison.Ordinal),
            "Fail-closed handling must remain armed until the committed journal is durably discarded");
    }

    [Fact]
    public void PostCommitUpgradeInstallsFailClosedTrapBeforeValidation()
    {
        var completion = Section(Installer, "complete_committed_upgrade()",
            "upgrade_miningcore_release()");

        var trap = completion.IndexOf("trap 'fail_committed_upgrade_health", StringComparison.Ordinal);
        Assert.True(trap >= 0);
        foreach(var operation in new[]
        {
            "[[ \"$INSTALL_TRANSACTION_DIR\"", "validate_reviewed_miningcore_candidate",
            "phase=\"$(read_transaction_state",
        })
            Assert.True(trap < completion.IndexOf(operation, StringComparison.Ordinal),
                $"Fail-closed trap must precede {operation}");
    }

    [Fact]
    public void UpgradeStopsRunningMiningcoreBeforePostgresMigration()
    {
        var upgrade = Section(Installer, "upgrade_miningcore_release()", "complete_committed_install()");
        var stop = upgrade.IndexOf("stop_miningcore_for_upgrade", StringComparison.Ordinal);
        var migrate = upgrade.IndexOf("upgrade_postgres_schema", StringComparison.Ordinal);

        Assert.True(stop >= 0 && migrate >= 0 && stop < migrate,
            "The old process must be stopped before schema migration begins");
    }

    private static string Section(string text, string start, string end)
    {
        var startIndex = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(startIndex >= 0, $"Missing section start: {start}");
        var endIndex = text.IndexOf(end, startIndex + start.Length, StringComparison.Ordinal);
        Assert.True(endIndex > startIndex, $"Missing section end after {start}: {end}");
        return text[startIndex..endIndex];
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while(directory != null)
        {
            if(File.Exists(Path.Combine(directory.FullName, "contrib", "install",
                   "install-ubuntu-24.04.sh")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root");
    }
}

using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace Miningcore.Tests.Install;

public class InstallerFilesystemTransactionRegressionTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string MainInstaller = File.ReadAllText(Path.Combine(RepositoryRoot,
        "contrib", "install", "install-ubuntu-24.04.sh"));
    private static readonly string WebUiInstaller = File.ReadAllText(Path.Combine(RepositoryRoot,
        "contrib", "install", "install-webui-static.sh"));

    [Fact]
    public void ExactUbuntuReleaseIsRequiredBeforeAnyInstallerMutation()
    {
        Assert.Contains("require_exact_ubuntu_24_04", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("\"${VERSION_ID:-}\" != \"24.04\"", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("24.04 or newer", MainInstaller, StringComparison.Ordinal);

        var main = Section(MainInstaller, "main() {", "if [[ \"${BASH_SOURCE[0]}\"");
        Assert.True(main.IndexOf("require_exact_ubuntu_24_04", StringComparison.Ordinal) <
                    main.IndexOf("begin_install_transaction", StringComparison.Ordinal));
    }

    [Fact]
    public void PackageInstallationFailsClosedInsteadOfUsingMutableAptSources()
    {
        Assert.DoesNotContain("apt-get ", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("apt-cache ", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("/etc/apt/sources.list", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("require_exact_package", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("postgresql-18=$POSTGRES_VERSION", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("dotnet-sdk-10.0=10.0.110-0ubuntu1~24.04.1", MainInstaller,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DatabaseCredentialsAreNeverBuildEnvironmentAndAreClearedAfterAtomicConfigPublication()
    {
        Assert.Contains("export -n MININGCORE_DB_USER MININGCORE_DB_PASSWORD", MainInstaller,
            StringComparison.Ordinal);

        var miningcoreBuild = Section(MainInstaller, "build_install_miningcore()", "build_install_multiflexcoin()");
        var multiflexBuild = Section(MainInstaller, "build_install_multiflexcoin()", "begin_install_transaction()");
        Assert.DoesNotContain("MININGCORE_DB_USER", miningcoreBuild, StringComparison.Ordinal);
        Assert.DoesNotContain("MININGCORE_DB_PASSWORD", miningcoreBuild, StringComparison.Ordinal);
        Assert.DoesNotContain("MININGCORE_DB_USER", multiflexBuild, StringComparison.Ordinal);
        Assert.DoesNotContain("MININGCORE_DB_PASSWORD", multiflexBuild, StringComparison.Ordinal);

        var renderer = Section(MainInstaller, "generate_miningcore_config()", "install_systemd_units()");
        Assert.Contains("MININGCORE_DB_USER=\"$MININGCORE_DB_USER\"", renderer, StringComparison.Ordinal);
        Assert.Contains("MININGCORE_DB_PASSWORD=\"$db_password\"", renderer, StringComparison.Ordinal);
        Assert.Contains("MFLEX_RPC_PASSWORD=\"$mflex_rpc_password\"", renderer, StringComparison.Ordinal);
        Assert.Contains("publish_managed_file", renderer, StringComparison.Ordinal);
        Assert.Contains("unset MININGCORE_DB_USER MININGCORE_DB_PASSWORD", renderer, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryManagedFilePublicationRejectsRedirectsAndHardlinksAndUsesAtomicRename()
    {
        foreach(var installer in new[] { MainInstaller, WebUiInstaller })
        {
            Assert.Contains("publish_managed_file()", installer, StringComparison.Ordinal);
            var publisher = Section(installer, "publish_managed_file()", "}\n", includeEnd: true);
            Assert.Contains("[[ -L \"$target\" ]]", publisher, StringComparison.Ordinal);
            Assert.Contains("stat -c '%h'", publisher, StringComparison.Ordinal);
            Assert.Contains("mv -fT -- \"$candidate\" \"$target\"", publisher, StringComparison.Ordinal);
            Assert.DoesNotContain("cat > /etc/", installer, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TransactionBackupsPreserveAclAndXattrsOrFailClosed()
    {
        foreach(var installer in new[] { MainInstaller, WebUiInstaller })
        {
            Assert.Contains("--acls", installer, StringComparison.Ordinal);
            Assert.Contains("--xattrs", installer, StringComparison.Ordinal);
            Assert.Contains("--xattrs-include=", installer, StringComparison.Ordinal);
            Assert.Contains("--numeric-owner", installer, StringComparison.Ordinal);
            Assert.Contains("stat -c '%h'", installer, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FirewallRollbackRestoresPersistentAndRuntimeState()
    {
        Assert.Contains("/etc/ufw", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("iptables-save", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("ip6tables-save", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("iptables-restore", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("ip6tables-restore", MainInstaller, StringComparison.Ordinal);
        Assert.True(MainInstaller.IndexOf("snapshot_ufw_state", StringComparison.Ordinal) <
                    MainInstaller.IndexOf("ufw limit", StringComparison.Ordinal));
    }

    [Fact]
    public void ExistingHttpsSiteIsNeverPublishedAsHttpOnly()
    {
        Assert.Contains("publish_existing_tls_or_http_challenge", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("/etc/letsencrypt/live/$DOMAIN/fullchain.pem", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("listen 443 ssl", WebUiInstaller, StringComparison.Ordinal);
        Assert.True(WebUiInstaller.IndexOf("publish_existing_tls_or_http_challenge", StringComparison.Ordinal) <
                    WebUiInstaller.IndexOf("certbot certonly", StringComparison.Ordinal));
    }

    [Fact]
    public void WebUiAndCertbotChangesRemainInParentTransactionUntilParentCommits()
    {
        var main = Section(MainInstaller, "main() {", "if [[ \"${BASH_SOURCE[0]}\"");
        var commit = Section(MainInstaller, "commit_install_transaction()", "recover_install_transaction()");

        Assert.Contains("WEBUI_TRANSACTION_OWNER", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("WEBUI_TRANSACTION_OWNER=parent", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("--rollback", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("install-webui-static.sh\" --commit", commit, StringComparison.Ordinal);
        Assert.Contains("mv -T -- \"$INSTALL_TRANSACTION_DIR\" \"$INSTALL_COMMITTED_DIR\"", commit,
            StringComparison.Ordinal);
        Assert.True(main.IndexOf("install-webui-static.sh\" --prepare", StringComparison.Ordinal) <
                    main.IndexOf("commit_install_transaction", StringComparison.Ordinal));

        Assert.Contains("WEBUI_TRANSACTION_OWNER", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("$WEBROOT", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("/etc/letsencrypt/live", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("/etc/letsencrypt/archive", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("/etc/letsencrypt/renewal", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("/etc/letsencrypt/accounts", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("rollback_webui_transaction", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("commit_webui_transaction", WebUiInstaller, StringComparison.Ordinal);
    }

    [Fact]
    public void ExactPersistentRuntimeAndActiveSystemdStatesAreRestoredOrRejected()
    {
        foreach(var installer in new[] { MainInstaller, WebUiInstaller })
        {
            Assert.Contains("enabled-runtime", installer, StringComparison.Ordinal);
            Assert.Contains("systemctl enable --runtime", installer, StringComparison.Ordinal);
            Assert.Contains("unsupported systemd", installer, StringComparison.Ordinal);
            Assert.Contains("systemctl is-active", installer, StringComparison.Ordinal);
            Assert.Contains("systemctl is-enabled", installer, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PublicWebUiNeverProxiesThePrivilegedAdminApi()
    {
        Assert.Equal(3, WebUiInstaller.Split("location ~* ^/api/admin(?:/|$) { return 404; }",
            StringSplitOptions.None).Length - 1);
        Assert.True(WebUiInstaller.IndexOf("location ~* ^/api/admin(?:/|$) { return 404; }", StringComparison.Ordinal) <
                    WebUiInstaller.IndexOf("location /api/", StringComparison.Ordinal));
    }

    [Fact]
    public void PostgresDiagnosticsNeverLogConnectionCredentials()
    {
        var program = File.ReadAllText(Path.Combine(RepositoryRoot, "src", "Miningcore", "Program.cs"));

        Assert.DoesNotContain("Using postgres connection string", program, StringComparison.Ordinal);
        Assert.Contains("Using postgres database", program, StringComparison.Ordinal);
        Assert.DoesNotContain("logger.Debug(()=> $\"Using postgres database {connectionString}", program,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingDatabaseMigrationsAreAtomicAndRevertedWithInstallerRollback()
    {
        var auxPowMigration = File.ReadAllText(Path.Combine(RepositoryRoot, "src", "Miningcore",
            "Persistence", "Postgres", "Scripts", "add_auxpow_candidates.sql"));
        var auditMigration = File.ReadAllText(Path.Combine(RepositoryRoot, "src", "Miningcore",
            "Persistence", "Postgres", "Scripts", "add_payout_outbox_reconciliation_audit.sql"));

        Assert.StartsWith("BEGIN;", auxPowMigration, StringComparison.Ordinal);
        Assert.EndsWith("COMMIT;\n", auxPowMigration, StringComparison.Ordinal);
        Assert.StartsWith("BEGIN;", auditMigration, StringComparison.Ordinal);
        Assert.EndsWith("COMMIT;\n", auditMigration, StringComparison.Ordinal);
        Assert.Contains("capture_existing_postgres_schema_state", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("rollback_existing_postgres_schema", MainInstaller, StringComparison.Ordinal);

        var rollback = Section(MainInstaller, "rollback_install_transaction()", "commit_install_transaction()");
        Assert.True(rollback.IndexOf("rollback_existing_postgres_schema", StringComparison.Ordinal) <
                    rollback.IndexOf("remove_created_postgres_objects", StringComparison.Ordinal));
        foreach(var state in new[] { "pre-aux-table", "pre-aux-parent-not-null",
                    "pre-outbox-table", "pre-outbox-open-index", "pre-audit-table", "pre-audit-index" })
            Assert.Contains(state, MainInstaller, StringComparison.Ordinal);
    }

    [Fact]
    public void WebUiRollbackNeverInfersAbsenceFromAMissingJournalRecord()
    {
        var snapshot = Section(WebUiInstaller, "snapshot_webui_path()", "restore_webui_path()");
        var restore = Section(WebUiInstaller, "restore_webui_path()", "capture_webui_unit_state()");
        var begin = Section(WebUiInstaller, "begin_webui_transaction()", "begin_nginx_transaction()");

        Assert.Contains("write_webui_transaction_file \"$key.exists\"", snapshot, StringComparison.Ordinal);
        Assert.Contains("write_webui_transaction_file \"$key.absent\"", snapshot, StringComparison.Ordinal);
        Assert.Contains("Invalid WebUI rollback decision", restore, StringComparison.Ordinal);
        Assert.Contains("write_webui_transaction_file phase initializing", begin, StringComparison.Ordinal);
        Assert.Contains("write_webui_transaction_file domain \"$DOMAIN\"", begin, StringComparison.Ordinal);
        Assert.Contains("write_webui_transaction_file webroot \"$WEBROOT\"", begin, StringComparison.Ordinal);
        Assert.Contains("write_webui_transaction_file phase active", begin, StringComparison.Ordinal);
        Assert.Contains("discard_webui_transaction", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("cleanup_discarded_webui_transaction", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("--recover)", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("prepare_webui_recovery_settings", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("WEBUI_DOMAIN webui-domain", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("WEBUI_ROOT webui-root", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("WEBUI_STATE webui-state not-started", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("WEBUI_PREPARED", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain(".transaction-cleanup.$$", WebUiInstaller, StringComparison.Ordinal);
    }

    [Fact]
    public void ParentTracksNestedWebUiLifecycleAcrossEveryCrashWindow()
    {
        var rollback = Section(MainInstaller, "rollback_nested_webui_transaction()",
            "rollback_install_transaction()");
        var main = Section(MainInstaller, "main() {", "if [[ \"${BASH_SOURCE[0]}\"");

        Assert.Contains("not-started|rolled-back", rollback, StringComparison.Ordinal);
        Assert.Contains("starting|active", rollback, StringComparison.Ordinal);
        Assert.Contains("set_transaction_state WEBUI_STATE webui-state rolled-back", rollback,
            StringComparison.Ordinal);
        Assert.Contains("Active nested WebUI rollback journal is missing", rollback, StringComparison.Ordinal);
        Assert.DoesNotContain("rm -rf --one-file-system -- \"$cleanup\"", rollback,
            StringComparison.Ordinal);
        Assert.True(main.IndexOf("set_transaction_state WEBUI_STATE webui-state starting",
                        StringComparison.Ordinal) <
                    main.IndexOf("install-webui-static.sh\" --prepare", StringComparison.Ordinal));
        Assert.True(main.IndexOf("install-webui-static.sh\" --prepare", StringComparison.Ordinal) <
                    main.IndexOf("set_transaction_state WEBUI_STATE webui-state active",
                        StringComparison.Ordinal));
    }

    [Fact]
    public void CommitIsAtomicallyPublishedAndPostCommitStartupRemainsRecoverable()
    {
        var commit = Section(MainInstaller, "commit_install_transaction()", "recover_install_transaction()");
        var main = Section(MainInstaller, "main() {", "if [[ \"${BASH_SOURCE[0]}\"");

        Assert.Contains("INSTALL_COMMITTED_DIR", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("INSTALL_START_PENDING", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("mv -T -- \"$INSTALL_TRANSACTION_DIR\" \"$INSTALL_COMMITTED_DIR\"", commit,
            StringComparison.Ordinal);
        Assert.DoesNotContain("rm -rf -- \"$INSTALL_TRANSACTION_DIR\"", commit, StringComparison.Ordinal);
        Assert.Contains("resume_committed_install", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("ConditionPathExists=!/var/lib/aalnase-pool-installer/start-pending", MainInstaller,
            StringComparison.Ordinal);
        Assert.Contains("cleanup_discarded_install_journals", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain(".${label}-cleanup.$$", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("local key=\"$1\" fallback=\"${2-}\" path=\"$INSTALL_TRANSACTION_DIR/state-$key\"",
            MainInstaller, StringComparison.Ordinal);
        Assert.True(main.IndexOf("commit_install_transaction", StringComparison.Ordinal) <
                    main.IndexOf("complete_committed_install", StringComparison.Ordinal));
    }

    [Fact]
    public void MaintenanceCleanupIsRestrictedToTheProductBackupNamespace()
    {
        Assert.DoesNotContain("find /root/backups -xdev", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("/root/backups/aalnase-pool", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("Refusing unsafe pool backup cleanup root", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("find /tmp /var/tmp", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("mflex-install", MainInstaller, StringComparison.Ordinal);
        Assert.DoesNotContain("mflex.*probe", MainInstaller, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerTransactionIsDurablyDiscoverableAfterInterruption()
    {
        Assert.Contains("INSTALL_TRANSACTION_ROOT=/var/lib/aalnase-pool-installer", MainInstaller,
            StringComparison.Ordinal);
        Assert.Contains("Incomplete prior installation or committed-start transaction", MainInstaller,
            StringComparison.Ordinal);
        Assert.Contains("sync -f", MainInstaller, StringComparison.Ordinal);
        Assert.Contains("WEBUI_TRANSACTION_ROOT=/var/lib/aalnase-pool-webui-installer", WebUiInstaller,
            StringComparison.Ordinal);
        Assert.Contains("Incomplete prior WebUI transaction", WebUiInstaller, StringComparison.Ordinal);
        Assert.Contains("/var/lib/aalnase-pool-installer/transaction/webui", WebUiInstaller,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingServiceDirectoryMetadataIsRestoredOnRollback()
    {
        var begin = Section(MainInstaller, "begin_install_transaction()", "activate_release_link()");
        var rollback = Section(MainInstaller, "rollback_install_transaction()", "commit_install_transaction()");

        Assert.Contains("capture_service_directory_states", begin, StringComparison.Ordinal);
        Assert.Contains("restore_service_directory_states", rollback, StringComparison.Ordinal);
        foreach(var path in new[] { "/etc/miningcore", "/var/log/miningcore", "/etc/multiflexcoin",
                    "/var/lib/multiflexcoin" })
            Assert.Contains(path, MainInstaller, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerNeverCreatesOrMutatesAWalletToDiscoverThePoolAddress()
    {
        var validator = Section(MainInstaller, "validate_install_settings()", "install_base_packages()");
        var wallet = Section(MainInstaller, "ensure_mflex_pool_address()", "start_miningcore_after_commit()");

        Assert.Contains("MFLEX_POOL_ADDRESS is required", validator, StringComparison.Ordinal);
        Assert.DoesNotContain("createwallet", wallet, StringComparison.Ordinal);
        Assert.DoesNotContain("getnewaddress", wallet, StringComparison.Ordinal);
        Assert.Contains("validateaddress", wallet, StringComparison.Ordinal);
    }

    [Fact]
    public void PostgresRollbackCompletesBeforeCommittedMiningcoreCanWrite()
    {
        var main = Section(MainInstaller, "main() {", "if [[ \"${BASH_SOURCE[0]}\"");
        var rollback = Section(MainInstaller, "rollback_install_transaction()", "commit_install_transaction()");

        Assert.True(main.IndexOf("commit_install_transaction", StringComparison.Ordinal) <
                    main.IndexOf("complete_committed_install", StringComparison.Ordinal));
        Assert.Contains("rollback_existing_postgres_schema", rollback, StringComparison.Ordinal);
        Assert.DoesNotContain("postgres-data-active", rollback, StringComparison.Ordinal);
    }

    [Fact]
    public void DocumentedCosignIdentityHasAnActualPinnedReleaseWorkflow()
    {
        var workflowPath = Path.Combine(RepositoryRoot, ".github", "workflows", "docker-publish.yml");
        Assert.True(File.Exists(workflowPath));
        var workflow = File.ReadAllText(workflowPath);

        Assert.Contains("cosign sign", workflow, StringComparison.Ordinal);
        Assert.Contains("${{ steps.push.outputs.digest }}", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("uses: actions/checkout@v", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("uses: docker/login-action@v", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("uses: docker/metadata-action@v", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("uses: docker/build-push-action@v", workflow, StringComparison.Ordinal);
        Assert.Contains("id-token: write", workflow, StringComparison.Ordinal);
        Assert.Contains("github.repository == 'Aalnase/miningcore-ubuntu24-mflex-webui'", workflow,
            StringComparison.Ordinal);
        Assert.Contains("tags:\n      - \"v*\"", workflow, StringComparison.Ordinal);
        foreach(Match match in Regex.Matches(workflow, @"(?m)^\s*uses:\s+([^\s]+)"))
            Assert.Matches(@"@[0-9a-f]{40}$", match.Groups[1].Value);
    }

    private static string Section(string text, string startMarker, string endMarker, bool includeEnd = false)
    {
        var start = text.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing section start: {startMarker}");
        var end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        Assert.True(end >= 0, $"Missing section end: {endMarker}");
        return text[start..(includeEnd ? end + endMarker.Length : end)];
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while(current != null)
        {
            if(File.Exists(Path.Combine(current.FullName, "contrib", "install", "install-ubuntu-24.04.sh")))
                return current.FullName;
            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root");
    }
}

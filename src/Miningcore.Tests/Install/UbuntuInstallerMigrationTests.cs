using System;
using System.IO;
using Xunit;

namespace Miningcore.Tests.Install;

public class UbuntuInstallerMigrationTests
{
    [Fact]
    public void ExistingDatabasePreflightsEntireOrderedMigrationChainBeforeForwardOnlyFence()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var preflightStart = installer.IndexOf("preflight_ordered_postgres_migrations()", StringComparison.Ordinal);
        var applyStart = installer.IndexOf("apply_pending_postgres_migrations()", StringComparison.Ordinal);
        var applyEnd = installer.IndexOf("\n}\n", applyStart, StringComparison.Ordinal);
        var apply = installer[applyStart..applyEnd];

        Assert.True(preflightStart >= 0);
        Assert.Contains("add_auxpow_candidates.sql", installer[preflightStart..applyStart],
            StringComparison.Ordinal);
        Assert.Contains("add_payout_outbox_identity.sql", installer[preflightStart..applyStart],
            StringComparison.Ordinal);
        Assert.Contains("add_payout_outbox_reconciliation_audit.sql", installer[preflightStart..applyStart],
            StringComparison.Ordinal);
        Assert.True(apply.IndexOf("preflight_ordered_postgres_migrations", StringComparison.Ordinal) <
            apply.IndexOf("POSTGRES_SCHEMA_COMMITTED", StringComparison.Ordinal));
    }

    [Fact]
    public void PreFenceLegacyAuxPowMigrationStateIsFullyRollbackJournaled()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        foreach(var state in new[]
        {
            "PRE_AUX_OPERATION_KEY_COLUMN",
            "PRE_AUX_OPERATION_KEY_NOT_NULL",
            "PRE_AUX_OPERATION_KEY_UNIQUE",
            "PRE_AUX_BLOCK_HASH_UNIQUE",
            "PRE_AUX_ACTIVE_BLOCK_INDEX",
            "PRE_AUX_OPERATION_KEY_CHECK",
            "PRE_AUX_CLAIM_CHECK",
            "PRE_AUX_NETWORK_ID_COLUMN",
            "PRE_AUX_NETWORK_ID_NOT_NULL",
            "PRE_AUX_DAEMON_ID_COLUMN",
            "PRE_AUX_DAEMON_ID_NOT_NULL",
            "PRE_AUX_CLAIM_GENERATION_COLUMN",
            "PRE_AUX_CHAIN_ID_CHECK",
        })
            Assert.Contains(state, installer, StringComparison.Ordinal);

        Assert.Contains("DROP CONSTRAINT IF EXISTS auxpow_candidates_operationkey_consistent", installer,
            StringComparison.Ordinal);
        Assert.Contains("DROP CONSTRAINT IF EXISTS auxpow_candidates_claim_consistent", installer,
            StringComparison.Ordinal);
        Assert.Contains("DROP CONSTRAINT IF EXISTS auxpow_candidates_operationkey_key", installer,
            StringComparison.Ordinal);
        Assert.Contains("ADD CONSTRAINT auxpow_candidates_blockhash_key UNIQUE (blockhash)", installer,
            StringComparison.Ordinal);
        Assert.Contains("DROP COLUMN IF EXISTS operationkey", installer, StringComparison.Ordinal);
        Assert.Contains("ALTER COLUMN operationkey DROP NOT NULL", installer, StringComparison.Ordinal);
        Assert.Contains("DROP COLUMN IF EXISTS auxiliarynetworkid", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingSchemaCommitIsDeferredAndRecoveryIsForwardOnly()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var applyStart = installer.IndexOf("apply_pending_postgres_migrations()", StringComparison.Ordinal);
        var applyEnd = installer.IndexOf("\n}\n", applyStart, StringComparison.Ordinal);
        var apply = installer[applyStart..applyEnd];
        var rollbackStart = installer.IndexOf("rollback_install_transaction()", StringComparison.Ordinal);
        var rollbackEnd = installer.IndexOf("\n}\n", rollbackStart, StringComparison.Ordinal);
        var rollback = installer[rollbackStart..rollbackEnd];
        var main = installer[installer.IndexOf("main() {", StringComparison.Ordinal)..];

        Assert.True(apply.IndexOf("POSTGRES_SCHEMA_COMMITTED", StringComparison.Ordinal) <
            apply.IndexOf("add_auxpow_candidates.sql", StringComparison.Ordinal));
        Assert.True(rollback.IndexOf("POSTGRES_SCHEMA_COMMITTED", StringComparison.Ordinal) <
            rollback.IndexOf("rollback_existing_postgres_schema", StringComparison.Ordinal));
        Assert.Contains("record_transaction_state phase forward-recovery", rollback, StringComparison.Ordinal);
        Assert.Contains("continue_forward_install_transaction", installer, StringComparison.Ordinal);
        Assert.True(main.IndexOf("apply_pending_postgres_migrations", StringComparison.Ordinal) <
            main.IndexOf("activate_pending_releases", StringComparison.Ordinal));
        Assert.True(main.IndexOf("activate_pending_releases", StringComparison.Ordinal) <
            main.IndexOf("commit_install_transaction", StringComparison.Ordinal));
    }

    [Fact]
    public void AuxPowCandidateSchemaKeysConcreteProofAttemptsInsteadOfChildHashGlobally()
    {
        var repositoryRoot = FindRepositoryRoot();
        var createdb = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts", "createdb.sql"));
        var migration = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts", "add_auxpow_candidates.sql"));

        Assert.Contains("operationkey TEXT NOT NULL UNIQUE", createdb, StringComparison.Ordinal);
        Assert.DoesNotContain("blockhash TEXT NOT NULL UNIQUE", createdb, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN IF NOT EXISTS operationkey TEXT", migration, StringComparison.Ordinal);
        Assert.Contains("DROP CONSTRAINT IF EXISTS auxpow_candidates_blockhash_key", migration,
            StringComparison.Ordinal);
        Assert.Contains("UNIQUE (operationkey)", migration, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX IF NOT EXISTS UQ_AUXPOW_CANDIDATES_POOL_ACTIVE_BLOCK",
            createdb, StringComparison.Ordinal);
        Assert.Contains("DROP INDEX IF EXISTS UQ_AUXPOW_CANDIDATES_POOL_ACTIVE_BLOCK",
            migration, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX UQ_AUXPOW_CANDIDATES_POOL_ACTIVE_BLOCK",
            migration, StringComparison.Ordinal);
        Assert.Contains("ON auxpow_candidates(poolid, blockhash)", createdb, StringComparison.Ordinal);
        Assert.Contains("WHERE status IN ('prepared', 'unknown', 'accepted')", createdb,
            StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT auxpow_candidates_status_check", createdb, StringComparison.Ordinal);
        Assert.Contains("DROP CONSTRAINT IF EXISTS auxpow_candidates_status_check", migration,
            StringComparison.Ordinal);
        Assert.Contains("ADD CONSTRAINT auxpow_candidates_status_check", migration,
            StringComparison.Ordinal);
        Assert.Contains("CHECK(status IN ('prepared', 'accepted', 'rejected', 'unknown')) NOT VALID",
            migration, StringComparison.Ordinal);
        Assert.Contains("DROP CONSTRAINT IF EXISTS auxpow_candidates_claim_consistent", migration,
            StringComparison.Ordinal);
        Assert.Contains("ADD CONSTRAINT auxpow_candidates_claim_consistent", migration,
            StringComparison.Ordinal);
        Assert.Contains("auxiliarynetworkid TEXT NOT NULL", createdb, StringComparison.Ordinal);
        Assert.Contains("auxpow_candidates_auxiliarychainid_check", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void PayoutOutboxIdentityMigrationConstrainsIdentityAndTransactionHashes()
    {
        var repositoryRoot = FindRepositoryRoot();
        var createdb = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts", "createdb.sql"));
        var migration = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts", "add_payout_outbox_identity.sql"));
        var repository = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Repositories",
            "AuxPowCandidateRepository.cs"));

        foreach(var constraint in new[]
                {
                    "payout_outbox_networkid_check", "payout_outbox_daemonid_check",
                    "payout_outbox_walletid_check", "payout_outbox_transactionid_check",
                    "payout_outbox_candidate_transactionid_check", "payout_outbox_candidate_state_check",
                    "payout_outbox_transaction_state_check",
                })
        {
            Assert.Contains(constraint, createdb, StringComparison.Ordinal);
            Assert.Contains(constraint, migration, StringComparison.Ordinal);
        }
        Assert.Contains("transactionid IS NULL OR transactionid ~ '^[0-9a-f]{64}$'", createdb,
            StringComparison.Ordinal);
        Assert.Contains("transactionid IS NULL OR transactionid ~ '^[0-9a-f]{64}$'", migration,
            StringComparison.Ordinal);
        Assert.Contains("'identity_mismatch', 'abandoned'", createdb, StringComparison.Ordinal);
        Assert.Contains("'identity_mismatch', 'abandoned'", migration, StringComparison.Ordinal);
        Assert.Contains("actual_metadata.enforced = 'YES'", repository, StringComparison.Ordinal);
    }

    [Fact]
    public void ReconciliationAuditMigrationRepairsAndValidatesCanonicalForeignKey()
    {
        var repositoryRoot = FindRepositoryRoot();
        var migration = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts",
            "add_payout_outbox_reconciliation_audit.sql"));

        Assert.Contains("ADD CONSTRAINT payout_outbox_reconciliation_audit_batchkey_fkey", migration,
            StringComparison.Ordinal);
        Assert.Contains("FOREIGN KEY(batchkey) REFERENCES payout_outbox(batchkey) NOT VALID", migration,
            StringComparison.Ordinal);
        Assert.Contains("VALIDATE CONSTRAINT payout_outbox_reconciliation_audit_batchkey_fkey", migration,
            StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN IF NOT EXISTS riskaccepted BOOLEAN NOT NULL DEFAULT false", migration,
            StringComparison.Ordinal);
        Assert.Contains("payout_outbox_reconciliation_risk_check", migration, StringComparison.Ordinal);
        Assert.Contains("abandon-ambiguous-broadcast", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingDatabaseUpgradeInstallsReconciliationAuditAfterPayoutOutbox()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        var outboxMigration = installer.IndexOf(
            "< \"$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_auxpow_candidates.sql\"",
            StringComparison.Ordinal);
        var identityMigration = installer.IndexOf(
            "< \"$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_identity.sql\"",
            StringComparison.Ordinal);
        var auditMigration = installer.IndexOf(
            "< \"$REPO_ROOT/src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_reconciliation_audit.sql\"",
            StringComparison.Ordinal);

        Assert.True(outboxMigration >= 0, "Installer must execute the payout-outbox migration");
        Assert.True(identityMigration > outboxMigration,
            "Identity migration missing");
        Assert.True(auditMigration > identityMigration, "Audit migration order invalid");
    }

    [Fact]
    public void ReconciliationAuditMigrationIsNotIgnored()
    {
        var repositoryRoot = FindRepositoryRoot();
        var gitignore = File.ReadAllText(Path.Combine(repositoryRoot, ".gitignore"));

        Assert.Contains("!src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_identity.sql",
            gitignore, StringComparison.Ordinal);
        Assert.Contains("!src/Miningcore/Persistence/Postgres/Scripts/add_payout_outbox_reconciliation_audit.sql",
            gitignore, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfiguredDatabaseRoleIsPassedToRoleSelectingSchemaScripts()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var createdb = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts", "createdb.sql"));
        var outboxMigration = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts", "add_auxpow_candidates.sql"));
        var identityMigration = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts", "add_payout_outbox_identity.sql"));
        var auditMigration = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Persistence", "Postgres", "Scripts",
            "add_payout_outbox_reconciliation_audit.sql"));

        foreach(var scriptName in new[]
                {
                    "createdb.sql", "add_auxpow_candidates.sql", "add_payout_outbox_identity.sql",
                    "add_payout_outbox_reconciliation_audit.sql",
                })
        {
            var offset = 0;
            var references = 0;
            while((offset = installer.IndexOf(scriptName, offset, StringComparison.Ordinal)) >= 0)
            {
                var prefixStart = Math.Max(0, offset - 240);
                Assert.Contains("-v miningcore_role=\"$db_user\"",
                    installer[prefixStart..offset], StringComparison.Ordinal);
                references++;
                offset += scriptName.Length;
            }

            Assert.True(references > 0, $"Installer does not execute {scriptName}");
        }
        Assert.Contains("SET ROLE :\"miningcore_role\";", createdb, StringComparison.Ordinal);
        Assert.Contains("SET ROLE :\"miningcore_role\";", outboxMigration, StringComparison.Ordinal);
        Assert.Contains("SET ROLE :\"miningcore_role\";", identityMigration, StringComparison.Ordinal);
        Assert.Contains("SET ROLE :\"miningcore_role\";", auditMigration, StringComparison.Ordinal);
    }

    [Fact]
    public void PrivilegedDatabaseBootstrapQuotesConfigurationAsSqlData()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var bootstrapStart = installer.IndexOf("setup_postgres_schema()", StringComparison.Ordinal);
        var bootstrapEnd = installer.IndexOf("build_install_miningcore()", bootstrapStart,
            StringComparison.Ordinal);
        var bootstrap = installer[bootstrapStart..bootstrapEnd];

        Assert.DoesNotContain("rolname = '${db_user}'", bootstrap, StringComparison.Ordinal);
        Assert.DoesNotContain("PASSWORD '${db_password}'", bootstrap, StringComparison.Ordinal);
        Assert.DoesNotContain("DATABASE ${db_name}", bootstrap, StringComparison.Ordinal);
        Assert.DoesNotContain("TO ${db_user}", bootstrap, StringComparison.Ordinal);
        Assert.Contains("format('CREATE ROLE %I LOGIN PASSWORD %L', :'db_user', :'db_password')", bootstrap,
            StringComparison.Ordinal);
        Assert.Contains("format('CREATE DATABASE %I OWNER %I', :'db_name', :'db_user')", bootstrap,
            StringComparison.Ordinal);
        Assert.Contains("format('ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO %I', :'db_user')",
            bootstrap, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedConfigTreatsShellConfigurationAsDataNotPythonSource()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var generatorStart = installer.IndexOf("generate_miningcore_config()", StringComparison.Ordinal);
        var generatorEnd = installer.IndexOf("install_systemd_units()", generatorStart,
            StringComparison.Ordinal);
        var generator = installer[generatorStart..generatorEnd];

        Assert.Contains("<<'PY'", generator, StringComparison.Ordinal);
        var pythonStart = generator.IndexOf("<<'PY'", StringComparison.Ordinal);
        var pythonEnd = generator.IndexOf("\nPY", pythonStart, StringComparison.Ordinal);
        var python = generator[pythonStart..pythonEnd];
        Assert.DoesNotContain("${", python, StringComparison.Ordinal);
        Assert.Contains("env_int('MININGCORE_GENERATED_API_RATE_LIMIT')", python,
            StringComparison.Ordinal);
        Assert.Contains("if not raw.isascii() or not raw.isdecimal()", python,
            StringComparison.Ordinal);
        Assert.Contains("os.environ['MININGCORE_GENERATED_POOL_ADDRESS']", python,
            StringComparison.Ordinal);
    }

    [Fact]
    public void WatchdogPassesAccountingPoolIdAsSqlData()
    {
        var repositoryRoot = FindRepositoryRoot();
        var watchdog = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "miningcore-fb-watchdog.sh"));

        Assert.DoesNotContain("WHERE poolid = '${ACCOUNTING_POOL_ID}'", watchdog,
            StringComparison.Ordinal);
        Assert.DoesNotContain("'${POOL_ID}'", watchdog, StringComparison.Ordinal);
        Assert.Contains("-v pool_id=\"$POOL_ID\"", watchdog, StringComparison.Ordinal);
        Assert.Contains("-v accounting_pool_id=\"$ACCOUNTING_POOL_ID\"", watchdog,
            StringComparison.Ordinal);
        Assert.Contains("WHERE poolid IN (:'pool_id', :'accounting_pool_id')", watchdog,
            StringComparison.Ordinal);
        Assert.Contains("<<'SQL'", watchdog, StringComparison.Ordinal);
    }

    [Fact]
    public void WebUiInstallerRejectsValuesThatCanAlterGeneratedHtmlOrNginx()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-webui-static.sh"));

        Assert.Contains("validate_webui_settings", installer, StringComparison.Ordinal);
        Assert.Contains("WEBUI_DOMAIN must be a valid DNS hostname", installer, StringComparison.Ordinal);
        Assert.Contains("MININGCORE_POOL_ID contains invalid characters", installer, StringComparison.Ordinal);
        Assert.Contains("MININGCORE_POOL_PORT must be an integer between 1 and 65535", installer,
            StringComparison.Ordinal);
        Assert.Contains("WEBUI_ROOT must be a normalized absolute path", installer, StringComparison.Ordinal);
        Assert.Contains("MININGCORE_API_UPSTREAM must use http://127.0.0.1:<port>/api/", installer,
            StringComparison.Ordinal);
        Assert.Contains("curl -fsSL --max-filesize 5242880 -o \"$logo_tmp\" -- \"$LOGO_URL\"",
            installer, StringComparison.Ordinal);
    }

    [Fact]
    public void MainInstallerValidatesWebUiIdentityBeforePrivilegedInstallation()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var settingsStart = installer.IndexOf("ask_webui_settings()", StringComparison.Ordinal);
        var settingsEnd = installer.IndexOf("install_base_packages()", settingsStart, StringComparison.Ordinal);
        var settings = installer[settingsStart..settingsEnd];

        Assert.Contains("WEBUI_DOMAIN must be a valid DNS hostname", settings, StringComparison.Ordinal);
        Assert.Contains("LETSENCRYPT_EMAIL must be a valid email address", settings, StringComparison.Ordinal);
    }

    [Fact]
    public void MainInstallerValidatesNumericAndGeneratedUnitSettingsBeforePrivilegedInstallation()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var main = installer[installer.IndexOf("main() {", StringComparison.Ordinal)..];
        var validation = main.IndexOf("validate_install_settings", StringComparison.Ordinal);
        var packages = main.IndexOf("install_base_packages", StringComparison.Ordinal);

        Assert.True(validation >= 0 && validation < packages,
            "Untrusted installer settings must be validated before package installation");
        Assert.Contains("validate_decimal_setting MFLEX_RPC_WAIT_SECONDS", installer, StringComparison.Ordinal);
        Assert.Contains("validate_decimal_setting MFLEX_SYNC_WAIT_SECONDS", installer, StringComparison.Ordinal);
        Assert.Contains("validate_decimal_setting POOL_RETENTION_DAYS", installer, StringComparison.Ordinal);
        Assert.Contains("validate_port_setting MININGCORE_POOL_PORT", installer, StringComparison.Ordinal);
        Assert.Contains("$name must be a decimal integer", installer, StringComparison.Ordinal);
        Assert.Contains("MININGCORE_DB_NAME contains invalid characters", installer, StringComparison.Ordinal);

        Assert.DoesNotContain("ufw --force reset", installer, StringComparison.Ordinal);
        Assert.Contains("No active sshd listener found; refusing to change or enable UFW", installer,
            StringComparison.Ordinal);
        Assert.Contains("preserved active SSH listener", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void WatchdogValidatesBackupAgeBeforeArithmeticEvaluation()
    {
        var repositoryRoot = FindRepositoryRoot();
        var watchdog = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "miningcore-fb-watchdog.sh"));
        var validation = watchdog.IndexOf("MAX_BACKUP_AGE_HOURS must be a decimal integer", StringComparison.Ordinal);
        var arithmetic = watchdog.IndexOf("age_hours > MAX_BACKUP_AGE_HOURS", StringComparison.Ordinal);

        Assert.True(validation >= 0 && validation < arithmetic,
            "MAX_BACKUP_AGE_HOURS must be validated before Bash arithmetic evaluates it");
    }

    [Fact]
    public void WatchdogConstrainsBackupRootAndMakesFindPathUnambiguous()
    {
        var repositoryRoot = FindRepositoryRoot();
        var watchdog = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "miningcore-fb-watchdog.sh"));

        Assert.Contains("^/var/backups/mflex-fb-payout", watchdog, StringComparison.Ordinal);
        Assert.Contains("os.open(component, flags, dir_fd=fd)", watchdog, StringComparison.Ordinal);
        Assert.Contains("st.st_uid != 0 or st.st_mode & 0o022", watchdog, StringComparison.Ordinal);
        Assert.Contains("os.scandir(fd)", watchdog, StringComparison.Ordinal);
        Assert.DoesNotContain("find \"$BACKUP_ROOT\"", watchdog, StringComparison.Ordinal);
        Assert.DoesNotContain("python3 -c", watchdog, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerPublishesBinariesAndSecretsThroughTrustedAtomicDestinations()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        Assert.Contains("ensure_secure_root_directory /opt/miningcore-releases 0755", installer,
            StringComparison.Ordinal);
        Assert.Contains("set_transaction_state PENDING_MININGCORE_RELEASE pending-miningcore-release", installer,
            StringComparison.Ordinal);
        Assert.Contains("install -d -o root -g root -m 0700 \"$release_dir\"", installer,
            StringComparison.Ordinal);
        Assert.DoesNotContain("-o /opt/miningcore)", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("chown -R miningcore:miningcore /opt/miningcore", installer,
            StringComparison.Ordinal);
        Assert.Contains("ensure_service_directory /etc/miningcore root miningcore 0750", installer,
            StringComparison.Ordinal);
        Assert.Contains("mktemp -p /etc/miningcore .config.json.XXXXXX", installer,
            StringComparison.Ordinal);
        Assert.Contains("publish_managed_file \"$config_tmp\" /etc/miningcore/config.json", installer,
            StringComparison.Ordinal);
        Assert.DoesNotContain("python3 - \"$REPO_ROOT/examples/multiflex_pool.json\" \"/etc/miningcore/config.json\"",
            installer, StringComparison.Ordinal);
        Assert.Contains("--preserve-env=MININGCORE_DB_PASSWORD", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("-v db_password=\"$db_password\"", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void WebUiUsesVerifiedLogoAndAtomicNginxPublicationWithoutMaskedActivationFailures()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-webui-static.sh"));

        Assert.Contains("curl -fsSL --max-filesize", installer, StringComparison.Ordinal);
        Assert.Contains("-o \"$logo_tmp\" -- \"$LOGO_URL\"", installer, StringComparison.Ordinal);
        Assert.Contains("validate_png \"$logo_tmp\"", installer, StringComparison.Ordinal);
        Assert.Contains("publish_nginx_config", installer, StringComparison.Ordinal);
        Assert.Contains("mktemp -p /etc/nginx/sites-available", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("cat > /etc/nginx/sites-available/miningcore-webui", installer,
            StringComparison.Ordinal);
        Assert.DoesNotContain("systemctl enable certbot.timer >/dev/null 2>&1 || true", installer,
            StringComparison.Ordinal);
        Assert.Contains("old_enabled_target=\"$(readlink -- \"$enabled\")\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("if ! systemctl reload nginx", installer, StringComparison.Ordinal);
        Assert.Contains("mv -fT -- \"$temporary\" \"$enabled\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("begin_nginx_transaction", installer, StringComparison.Ordinal);
        Assert.Contains("trap webui_exit_handler EXIT\nbegin_nginx_transaction", installer,
            StringComparison.Ordinal);
        Assert.Contains("rollback_nginx_transaction", installer, StringComparison.Ordinal);
        Assert.Contains("write_webui_transaction_file \"$prefix.active\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("write_webui_transaction_file \"$prefix.enabled\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("snapshot_webui_path \"$hook_dir\" renewal-hook", installer,
            StringComparison.Ordinal);
        Assert.Contains("$WEBUI_TRANSACTION_DIR/$key.exists", installer, StringComparison.Ordinal);
        Assert.Contains("restore_webui_unit_state nginx", installer, StringComparison.Ordinal);
        Assert.Contains("restore_webui_unit_state certbot.timer", installer, StringComparison.Ordinal);
        Assert.Contains("Refusing to replace an existing TLS site with an HTTP-only challenge configuration", installer,
            StringComparison.Ordinal);
        Assert.Contains("/etc/letsencrypt/renewal-hooks/deploy/reload-nginx", installer,
            StringComparison.Ordinal);
        Assert.Contains("nginx -t && systemctl reload nginx", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void HardeningActivationFailuresAreNotIgnored()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        Assert.DoesNotContain("sysctl --system >/dev/null || true", installer, StringComparison.Ordinal);
        Assert.Contains("sysctl --system >/dev/null", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void SourceCheckoutRejectsGitOptionsBeforePrivilegedFilesystemChanges()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var functionStart = installer.IndexOf("build_install_multiflexcoin()", StringComparison.Ordinal);
        var functionEnd = installer.IndexOf("generate_multiflex_conf()", functionStart, StringComparison.Ordinal);
        var function = installer[functionStart..functionEnd];

        var validation = function.IndexOf("validate_multiflex_source_settings", StringComparison.Ordinal);
        var filesystemMutation = function.IndexOf("ensure_secure_root_directory /opt", StringComparison.Ordinal);
        Assert.True(validation >= 0 && validation < filesystemMutation,
            "Git source settings must be validated before privileged filesystem changes");
        Assert.Contains("local commit=\"${MFLEX_COMMIT:-fc5a9e90114dbd900172f5888fb68c2d1202fb91}\"", function,
            StringComparison.Ordinal);
        Assert.Contains("runuser -u \"$build_user\" -- git -C \"$src_dir\" fetch --no-tags --depth 1 origin \"$commit\"", function,
            StringComparison.Ordinal);
        Assert.Contains("runuser -u \"$build_user\" -- git -C \"$src_dir\" checkout --detach FETCH_HEAD", function,
            StringComparison.Ordinal);
        Assert.Contains("runuser -u \"$build_user\" -- git -C \"$src_dir\" rev-parse HEAD", function,
            StringComparison.Ordinal);
        Assert.Contains("MFLEX_COMMIT must be a lowercase full Git commit hash", installer,
            StringComparison.Ordinal);
        Assert.Contains("create_ephemeral_build_user", function, StringComparison.Ordinal);
        Assert.DoesNotContain("/usr/local/src/multiflexcoin", function, StringComparison.Ordinal);
    }

    [Fact]
    public void NativePantheraBuildUsesAndVerifiesImmutableCommit()
    {
        var repositoryRoot = FindRepositoryRoot();
        var buildScript = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "build-libs-linux.sh"));

        Assert.Contains("PANTHERA_COMMIT=12ce56720e11667e80267edbc7a035a666afa7c2", buildScript,
            StringComparison.Ordinal);
        Assert.Contains("git checkout \"$PANTHERA_COMMIT\"", buildScript, StringComparison.Ordinal);
        Assert.Contains("test \"$(git rev-parse HEAD)\" = \"$PANTHERA_COMMIT\"", buildScript,
            StringComparison.Ordinal);
        Assert.Contains("RANDOMX_COMMIT=102f8acf90a7649ada410de5499a7ec62e49e1da", buildScript,
            StringComparison.Ordinal);
        Assert.Contains("git checkout \"$RANDOMX_COMMIT\"", buildScript, StringComparison.Ordinal);
        Assert.DoesNotContain("git checkout tags/", buildScript, StringComparison.Ordinal);
    }

    [Fact]
    public void NativeBuildIsFailFastAndPublishesOnlyCurrentManifest()
    {
        var repositoryRoot = FindRepositoryRoot();
        var buildScript = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "build-libs-linux.sh"));

        Assert.Contains("set -euo pipefail", buildScript, StringComparison.Ordinal);
        Assert.Contains("BUILD_TMP=$(mktemp -d", buildScript, StringComparison.Ordinal);
        Assert.Contains("old_libraries=(\"$OutDir\"/*.so)", buildScript, StringComparison.Ordinal);
        Assert.Contains("expected_libraries=(", buildScript, StringComparison.Ordinal);
        Assert.Contains("native build did not produce regular non-empty", buildScript, StringComparison.Ordinal);
        Assert.DoesNotContain("cd /tmp", buildScript, StringComparison.Ordinal);

        var project = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Miningcore.csproj"));
        Assert.DoesNotContain("<Libs Include=\"$(OutDir)*.so\"", project, StringComparison.Ordinal);
        Assert.Contains("$(OutDir)libmultihash.so;$(OutDir)libbeamhash.so", project,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PrivilegedRepositoryBootstrapsUsePinnedTrustMaterial()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        Assert.DoesNotContain("packages.microsoft.com", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("apt.postgresql.org", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get", installer, StringComparison.Ordinal);
        Assert.Contains("dotnet-sdk-10.0=10.0.110-0ubuntu1~24.04.1", installer,
            StringComparison.Ordinal);
        Assert.Contains("POSTGRES_VERSION=18.4-1.pgdg24.04+1", installer,
            StringComparison.Ordinal);
        Assert.Contains("require_exact_package postgresql-18 \"$POSTGRES_VERSION\"", installer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NugetRestoreIsLockedAndXelisVendorProvenanceIsVerified()
    {
        var repositoryRoot = FindRepositoryRoot();
        var project = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Miningcore.csproj"));
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        Assert.True(File.Exists(Path.Combine(repositoryRoot, "NuGet.Config")));
        Assert.True(File.Exists(Path.Combine(repositoryRoot, "src", "Miningcore", "packages.lock.json")));
        Assert.Contains("<RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>", project,
            StringComparison.Ordinal);
        Assert.Contains("<RestoreLockedMode>true</RestoreLockedMode>", project, StringComparison.Ordinal);
        Assert.Contains("<RemoveDir Directories=\"$(XelisHashV3BuildDir)\" />", project,
            StringComparison.Ordinal);
        Assert.Contains("verify-xelis-vendor.sh", project, StringComparison.Ordinal);
        Assert.Contains("dotnet restore src/Miningcore/Miningcore.csproj --locked-mode", installer,
            StringComparison.Ordinal);
        Assert.Contains("dotnet publish src/Miningcore/Miningcore.csproj", installer, StringComparison.Ordinal);
        Assert.Contains("--no-restore", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerBuildsAsEphemeralUsersAndPublishesAllowlistedRootOwnedReleases()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        Assert.DoesNotContain("id -u miningcore-build", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("NUGET_PACKAGES=/var/lib/miningcore-build", installer,
            StringComparison.Ordinal);
        Assert.Contains("create_ephemeral_build_user", installer, StringComparison.Ordinal);
        Assert.Contains("retire_ephemeral_build_user", installer, StringComparison.Ordinal);
        Assert.Equal(2, installer.Split("DOTNET_CLI_HOME=\"$build_root\"",
            StringSplitOptions.None).Length - 1);
        Assert.Contains("runuser -u \"$build_user\" -- cmake", installer, StringComparison.Ordinal);
        Assert.Contains("validate_unprivileged_build_tree", installer, StringComparison.Ordinal);
        Assert.Contains("Multiflex staged install contains unexpected files", installer,
            StringComparison.Ordinal);
        Assert.Contains("PENDING_MININGCORE_RELEASE", installer, StringComparison.Ordinal);
        Assert.Contains("PENDING_MULTIFLEX_RELEASE", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerActivationHasReleaseAndConfigurationRollback()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var main = installer[installer.IndexOf("main() {", StringComparison.Ordinal)..];

        Assert.Contains("trap 'rollback_install_transaction $?' EXIT ERR", installer,
            StringComparison.Ordinal);
        Assert.Contains("trap 'rollback_install_transaction 130' INT", installer,
            StringComparison.Ordinal);
        Assert.Contains("trap 'rollback_install_transaction 143' TERM", installer,
            StringComparison.Ordinal);
        Assert.Contains("restore_release_link /opt/miningcore", installer, StringComparison.Ordinal);
        Assert.Contains("restore_release_link /opt/multiflexcoin", installer, StringComparison.Ordinal);
        Assert.Contains("/etc/systemd/system/miningcore.service", installer, StringComparison.Ordinal);
        Assert.Contains("/etc/systemd/system/aalnase-pool-maintenance.timer", installer,
            StringComparison.Ordinal);
        Assert.Contains("/etc/sysctl.d/99-aalnase-pool-hardening.conf", installer,
            StringComparison.Ordinal);
        Assert.Contains("/etc/fail2ban/jail.d/sshd-aalnase.conf", installer,
            StringComparison.Ordinal);
        Assert.Contains("OLD_MAINTENANCE_TIMER_ENABLED", installer, StringComparison.Ordinal);
        Assert.Contains("rollback_failed=true", installer, StringComparison.Ordinal);
        Assert.Contains("mv -fT -- \"$temporary\" \"$link\"", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("mv -fT -- \"$old_legacy\" \"$link\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("rm -f -- \"$link\"", installer, StringComparison.Ordinal);
        Assert.Contains("mv -T -- \"$old_legacy\" \"$link\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("sync -f -- \"${link%/*}\"", installer, StringComparison.Ordinal);
        Assert.Contains("if [[ \"$release_restore_failed\" == false ]]", installer,
            StringComparison.Ordinal);
        Assert.DoesNotContain("rm -f -- \"$link\"\n  if [[ -n \"$old_link\" ]]", installer,
            StringComparison.Ordinal);
        Assert.True(main.IndexOf("activate_pending_releases", StringComparison.Ordinal) <
            main.IndexOf("commit_install_transaction", StringComparison.Ordinal));
        Assert.True(main.IndexOf("commit_install_transaction", StringComparison.Ordinal) <
            main.IndexOf("complete_committed_install", StringComparison.Ordinal));
        var completion = installer[installer.IndexOf("complete_committed_install()", StringComparison.Ordinal)..
            installer.IndexOf("resume_committed_install()", StringComparison.Ordinal)];
        Assert.True(completion.IndexOf("ensure_mflex_pool_address", StringComparison.Ordinal) <
            completion.IndexOf("remove_install_start_pending", StringComparison.Ordinal));
        Assert.True(completion.IndexOf("remove_install_start_pending", StringComparison.Ordinal) <
            completion.IndexOf("start_miningcore_after_commit", StringComparison.Ordinal));
        Assert.True(completion.IndexOf("start_miningcore_after_commit", StringComparison.Ordinal) <
            completion.IndexOf("start_maintenance_after_commit", StringComparison.Ordinal));
        var commit = main.IndexOf("commit_install_transaction", StringComparison.Ordinal);
        Assert.DoesNotContain("start_maintenance_after_commit", main[..commit], StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerRejectsNonAmd64BeforeAnyPackageOrTransactionMutation()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var main = installer[installer.IndexOf("main() {", StringComparison.Ordinal)..];

        Assert.Contains("require_amd64", installer, StringComparison.Ordinal);
        Assert.Contains("dpkg --print-architecture", installer, StringComparison.Ordinal);
        Assert.Contains("uname -m", installer, StringComparison.Ordinal);
        Assert.True(main.IndexOf("require_amd64", StringComparison.Ordinal) <
            main.IndexOf("install_base_packages", StringComparison.Ordinal));
        Assert.True(main.IndexOf("require_amd64", StringComparison.Ordinal) <
            main.IndexOf("begin_install_transaction", StringComparison.Ordinal));
    }

    [Fact]
    public void InstallerPersistsRollbackJournalBeforeDeclaringTransactionActive()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var beginStart = installer.IndexOf("begin_install_transaction()", StringComparison.Ordinal);
        var beginEnd = installer.IndexOf("activate_release_link()", beginStart, StringComparison.Ordinal);
        var begin = installer[beginStart..beginEnd];

        Assert.Contains("record_transaction_state", installer, StringComparison.Ordinal);
        Assert.Contains("load_install_transaction_state", installer, StringComparison.Ordinal);
        Assert.Contains("recover_install_transaction", installer, StringComparison.Ordinal);
        Assert.Contains("sync -f -- \"$temporary\"", installer, StringComparison.Ordinal);
        Assert.Contains("sync -f -- \"$INSTALL_TRANSACTION_DIR\"", begin, StringComparison.Ordinal);
        Assert.True(begin.LastIndexOf("record_transaction_state phase active", StringComparison.Ordinal) >
            begin.IndexOf("capture_unit_state ufw", StringComparison.Ordinal));
        Assert.Contains("--recover", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingDatabaseRoleIsNeverRotatedBeforeConfigurationActivation()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var start = installer.IndexOf("setup_postgres_schema()", StringComparison.Ordinal);
        var end = installer.IndexOf("create_ephemeral_build_user()", start, StringComparison.Ordinal);
        var setup = installer[start..end];

        Assert.Contains("Existing PostgreSQL role requires MININGCORE_DB_PASSWORD", setup,
            StringComparison.Ordinal);
        Assert.Contains("PGPASSWORD=\"$db_password\" psql -h 127.0.0.1", setup,
            StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER ROLE", setup, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryReleaseBuildPathUsesLockedRestoreOrFailsClosed()
    {
        var repositoryRoot = FindRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Combine(repositoryRoot, "Dockerfile"));
        var ubuntu = File.ReadAllText(Path.Combine(repositoryRoot, "build-ubuntu-24.04.sh"));

        Assert.Contains("@sha256:", dockerfile, StringComparison.Ordinal);
        Assert.Contains("dotnet restore src/Miningcore/Miningcore.csproj --locked-mode", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("dotnet publish src/Miningcore/Miningcore.csproj --no-restore", dockerfile,
            StringComparison.Ordinal);
        Assert.DoesNotContain("submodule update --init --recursive || true", dockerfile,
            StringComparison.Ordinal);
        Assert.Contains("dotnet restore src/Miningcore/Miningcore.csproj --locked-mode", ubuntu,
            StringComparison.Ordinal);
        foreach(var script in new[] { "build-debian-11.sh", "build-debian-12.sh",
                    "build-ubuntu-20.04.sh", "build-ubuntu-21.04.sh" })
        {
            var legacy = File.ReadAllText(Path.Combine(repositoryRoot, script));
            Assert.Contains("no longer a supported release-build environment", legacy,
                StringComparison.Ordinal);
            Assert.Contains("exit 1", legacy, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ContainerDocumentationUsesOnlyImmutableVerifiedDigests()
    {
        var repositoryRoot = FindRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Combine(repositoryRoot, "Dockerfile"));
        var readme = File.ReadAllText(Path.Combine(repositoryRoot, "README.md"));

        Assert.DoesNotContain("# syntax=docker/dockerfile:", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("aalnase-miningcore:main", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("aalnase-miningcore:v1.0.0-aalnase", readme, StringComparison.Ordinal);
        Assert.Contains("IMAGE_DIGEST=sha256:", readme, StringComparison.Ordinal);
        Assert.Contains("cosign verify", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void HostBuildAndStandaloneWebUiPathsDoNotInstallMutableAptCandidates()
    {
        var repositoryRoot = FindRepositoryRoot();
        var ubuntu24 = File.ReadAllText(Path.Combine(repositoryRoot, "build-ubuntu-24.04.sh"));
        var ubuntu22 = File.ReadAllText(Path.Combine(repositoryRoot, "build-ubuntu-22.04.sh"));
        var webui = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-webui-static.sh"));

        Assert.DoesNotContain("apt-get", ubuntu24, StringComparison.Ordinal);
        Assert.Contains("require_exact_version", ubuntu24, StringComparison.Ordinal);
        Assert.Contains("no longer a supported release-build environment", ubuntu22,
            StringComparison.Ordinal);
        Assert.Contains("exit 1", ubuntu22, StringComparison.Ordinal);
        Assert.DoesNotContain("apt-get", webui, StringComparison.Ordinal);
        Assert.Contains("require_exact_package nginx 1.24.0-2ubuntu7.15", webui,
            StringComparison.Ordinal);
        Assert.Contains("require_exact_package certbot 2.9.0-1", webui,
            StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsPublishUsesCleanStageAndExactNativeAllowlist()
    {
        var repositoryRoot = FindRepositoryRoot();
        var script = File.ReadAllText(Path.Combine(repositoryRoot, "build-windows.bat"));
        var project = File.ReadAllText(Path.Combine(repositoryRoot,
            "src", "Miningcore", "Miningcore.csproj"));

        Assert.Contains("rmdir /s /q", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--locked-mode", script, StringComparison.Ordinal);
        Assert.Contains("--no-restore", script, StringComparison.Ordinal);
        Assert.Contains("Unexpected Windows native DLL", script, StringComparison.Ordinal);
        Assert.DoesNotContain("win-x64\\*.dll", project, StringComparison.Ordinal);
        foreach(var dll in new[] { "libcryptonote.dll", "libethhash.dll", "libcryptonight.dll",
                    "libmultihash.dll", "libzmq.dll", "librandomarq.dll", "libkawpow.dll",
                    "librandomx.dll" })
            Assert.Contains(dll, project, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerFailsWhenMiningcoreDoesNotBecomeActive()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var functionStart = installer.IndexOf("start_miningcore_after_commit()", StringComparison.Ordinal);
        var functionEnd = installer.IndexOf("print_summary()", functionStart, StringComparison.Ordinal);
        var function = installer[functionStart..functionEnd];

        Assert.DoesNotContain("systemctl restart miningcore || true", function, StringComparison.Ordinal);
        Assert.Contains("systemctl restart miningcore", function, StringComparison.Ordinal);
        Assert.Contains("systemctl is-active --quiet miningcore", function, StringComparison.Ordinal);
        Assert.Contains("return 1", function, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiflexConfigurationValidatesEveryPortAndLineValue()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var generatorStart = installer.IndexOf("generate_multiflex_conf()", StringComparison.Ordinal);
        var generatorEnd = installer.IndexOf("generate_miningcore_config()", generatorStart,
            StringComparison.Ordinal);
        var generator = installer[generatorStart..generatorEnd];

        Assert.Contains("validate_multiflex_config_settings", generator, StringComparison.Ordinal);
        Assert.Contains("validate_port_setting MFLEX_RPC_PORT", installer, StringComparison.Ordinal);
        Assert.Contains("validate_port_setting MFLEX_P2P_PORT", installer, StringComparison.Ordinal);
        Assert.Contains("validate_port_setting MFLEX_ZMQ_BLOCK_PORT", installer, StringComparison.Ordinal);
        Assert.Contains("validate_port_setting MFLEX_ZMQ_TX_PORT", installer, StringComparison.Ordinal);
        Assert.Contains("validate_config_atom MFLEX_RPC_USER", installer, StringComparison.Ordinal);
        Assert.Contains("validate_config_atom MFLEX_RPC_PASSWORD", installer, StringComparison.Ordinal);
        Assert.Contains("validate_config_atom MFLEX_POOL_WALLET_NAME", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void MiningcoreDaemonConfigurationUsesBoundedValidatedPorts()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        Assert.Contains("'port': env_int('MFLEX_RPC_PORT', maximum=65535)", installer,
            StringComparison.Ordinal);
        Assert.Contains("env_int('MFLEX_ZMQ_BLOCK_PORT', maximum=65535)", installer,
            StringComparison.Ordinal);
        Assert.DoesNotContain("'port': int(os.environ['MFLEX_RPC_PORT'])", installer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublicPoolInstallerEnablesDurablePayoutOutbox()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));

        Assert.Contains("pool['paymentProcessing']['payoutOutboxEnabled'] = True", installer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MultiflexExampleEnablesDurablePayoutOutbox()
    {
        var repositoryRoot = FindRepositoryRoot();
        var example = File.ReadAllText(Path.Combine(repositoryRoot,
            "examples", "multiflex_pool.json"));

        Assert.Contains("\"payoutOutboxEnabled\": true", example, StringComparison.Ordinal);
    }

    [Fact]
    public void WebUiHtmlTemplateIsNotExpandedByBash()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-webui-static.sh"));

        Assert.Contains("<<'HTML'", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("<<HTML", installer, StringComparison.Ordinal);
        Assert.Contains("<<'PY'", installer, StringComparison.Ordinal);
        Assert.Contains("os.environ['WEBUI_DOMAIN']", installer, StringComparison.Ordinal);
        Assert.Contains("os.environ['MININGCORE_POOL_ID']", installer, StringComparison.Ordinal);
        Assert.Contains("os.environ['MININGCORE_POOL_PORT']", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void WebUiInstallerPublishesOnlyInsideTrustedRootOwnedWebRoot()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-webui-static.sh"));

        Assert.Contains("^/var/www/[A-Za-z0-9_-]+$", installer, StringComparison.Ordinal);
        Assert.Contains("validate_webui_path_security", installer, StringComparison.Ordinal);
        Assert.Contains("[[ -L \"$path\" ]]", installer, StringComparison.Ordinal);
        Assert.Contains("stat -c '%u %a' -- \"$path\"", installer, StringComparison.Ordinal);
        Assert.Contains("[[ -L \"$WEBROOT/index.html\" ]]", installer, StringComparison.Ordinal);
        Assert.Contains("[[ -L \"$WEBROOT/assets/mflex.png\" ]]", installer, StringComparison.Ordinal);
        Assert.Contains("mktemp -p \"$WEBROOT\" .index.html.XXXXXX", installer, StringComparison.Ordinal);
        Assert.Contains("mktemp -p \"$WEBROOT/assets\" .mflex.png.XXXXXX", installer,
            StringComparison.Ordinal);
        Assert.Contains("publish_managed_file \"$index_tmp\" \"$WEBROOT/index.html\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("publish_managed_file \"$logo_tmp\" \"$WEBROOT/assets/mflex.png\"", installer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void InstallerRollbackRemovesOnlyAccountsAndDatabaseObjectsCreatedByThisRun()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var rollbackStart = installer.IndexOf("rollback_install_transaction()", StringComparison.Ordinal);
        var rollbackEnd = installer.IndexOf("commit_install_transaction()", rollbackStart,
            StringComparison.Ordinal);
        var rollback = installer[rollbackStart..rollbackEnd];

        Assert.Contains("set_transaction_state CREATED_MININGCORE_USER created-miningcore-user miningcore", installer,
            StringComparison.Ordinal);
        Assert.Contains("set_transaction_state CREATED_MULTIFLEX_USER created-multiflex-user multiflex", installer,
            StringComparison.Ordinal);
        Assert.Contains("set_transaction_state CREATED_POSTGRES_ROLE created-postgres-role \"$db_user\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("set_transaction_state CREATED_POSTGRES_DATABASE created-postgres-database \"$db_name\"", installer,
            StringComparison.Ordinal);
        Assert.Contains("remove_created_postgres_objects", rollback, StringComparison.Ordinal);
        Assert.Contains("remove_created_service_users", rollback, StringComparison.Ordinal);
        Assert.True(rollback.IndexOf("remove_created_postgres_objects", StringComparison.Ordinal) <
            rollback.IndexOf("restore_unit_state postgresql", StringComparison.Ordinal));
    }

    [Fact]
    public void RpcAndDatabaseCredentialsExistOnlyInRendererScope()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var daemonStart = installer.IndexOf("generate_multiflex_conf()", StringComparison.Ordinal);
        var miningcoreStart = installer.IndexOf("generate_miningcore_config()", daemonStart,
            StringComparison.Ordinal);
        var daemonRenderer = installer[daemonStart..miningcoreStart];
        var miningcoreEnd = installer.IndexOf("install_systemd_units()", miningcoreStart,
            StringComparison.Ordinal);
        var miningcoreRenderer = installer[miningcoreStart..miningcoreEnd];

        Assert.DoesNotContain("MFLEX_RPC_PASSWORD=\"$rpc_password\"", daemonRenderer,
            StringComparison.Ordinal);
        Assert.Contains("unset MFLEX_RPC_PASSWORD", daemonRenderer, StringComparison.Ordinal);
        Assert.Contains("local db_password mflex_rpc_password", miningcoreRenderer,
            StringComparison.Ordinal);
        Assert.Contains("MININGCORE_DB_PASSWORD=\"$db_password\"", miningcoreRenderer,
            StringComparison.Ordinal);
        Assert.Contains("MFLEX_RPC_PASSWORD=\"$mflex_rpc_password\"", miningcoreRenderer,
            StringComparison.Ordinal);
        Assert.Contains("unset MININGCORE_DB_PASSWORD MFLEX_RPC_PASSWORD", miningcoreRenderer,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ReviewedUpgradeVerifiesSignedCandidateEnvelopeBeforeExtractionOrMigration()
    {
        var repositoryRoot = FindRepositoryRoot();
        var installer = File.ReadAllText(Path.Combine(repositoryRoot,
            "contrib", "install", "install-ubuntu-24.04.sh"));
        var start = installer.IndexOf("preflight_and_upgrade_reviewed_release_bundle()", StringComparison.Ordinal);
        var end = installer.IndexOf("upgrade_miningcore_release()", start, StringComparison.Ordinal);
        var function = installer[start..end];
        var envelope = function.IndexOf("prevalidate-release-archives.py", StringComparison.Ordinal);
        var migration = function.IndexOf("preflight_payout_outbox_identity_migration", StringComparison.Ordinal);
        var extraction = function.IndexOf("tar --extract --gzip", StringComparison.Ordinal);

        Assert.Contains("release-envelope release-envelope.sig", function, StringComparison.Ordinal);
        Assert.Contains("$EXPECTED_UPGRADE_CANDIDATE_SHA256", function, StringComparison.Ordinal);
        Assert.True(envelope >= 0 && envelope < migration && migration < extraction,
            "Signed release tuple and migration preflight must run before candidate extraction");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while(directory != null)
        {
            if(File.Exists(Path.Combine(directory.FullName, "contrib", "install", "install-ubuntu-24.04.sh")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the repository root");
    }
}

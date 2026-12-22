#!/usr/bin/env python3
"""Executable static regressions for release/build hardening invariants."""

from __future__ import annotations

import importlib.util
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
INSTALLER = ROOT / "contrib/install/install-ubuntu-24.04.sh"

EXPECTED_LINUX_NATIVE = {
    "libbeamhash.so",
    "libblake3_dotnet.so",
    "libcortexcuckoocycle.so",
    "libcryptonight.so",
    "libcryptonote.so",
    "libdero.so",
    "libetchash.so",
    "libethhash.so",
    "libethhashb3.so",
    "libfiropow.so",
    "libkawpow.so",
    "libmeowpow.so",
    "libmeraki.so",
    "libmultihash.so",
    "libnexapow.so",
    "libpanthera.so",
    "libphihash.so",
    "libprogpowz.so",
    "librandomarq.so",
    "librandomx.so",
    "libsccpow.so",
    "libubqhash.so",
    "libverushash.so",
    "libxelishashv3.so",
    "libzanonote.so",
}

EXPECTED_WINDOWS_NATIVE = {
    "blake3_dotnet.dll",
    "libcryptonight.dll",
    "libcryptonote.dll",
    "libethhash.dll",
    "libkawpow.dll",
    "libmultihash.dll",
    "librandomarq.dll",
    "librandomx.dll",
    "libxelishashv3.dll",
    "libzmq.dll",
}


def read(relative: str) -> str:
    return (ROOT / relative).read_text(encoding="utf-8")


def quoted_names(text: str, suffix: str) -> set[str]:
    return set(re.findall(rf"\b((?:lib)?[A-Za-z0-9_]+\.{re.escape(suffix)})\b", text))


class DockerHardeningTests(unittest.TestCase):
    def test_builder_and_runtime_are_unprivileged(self) -> None:
        dockerfile = read("Dockerfile")
        stages = re.split(r"(?m)^FROM ", dockerfile)[1:]
        self.assertEqual(2, len(stages), "expected one builder and one runtime stage")
        builder, runtime = stages

        self.assertRegex(builder, r"(?m)^COPY --chown=[^ ]+ \. \.$")
        self.assertRegex(builder, r"(?m)^USER [^\s:]+(?::[^\s]+)?$")
        self.assertLess(builder.index("USER "), builder.index("dotnet restore"))
        self.assertRegex(runtime, r"(?m)^COPY --chown=[^ ]+ --from=build ")
        self.assertRegex(runtime, r"(?m)^USER [^\s:]+(?::[^\s]+)?$")
        self.assertLess(runtime.index("COPY --chown="), runtime.index("USER "))


class CiSupplyChainTests(unittest.TestCase):
    def test_nuget_requires_pinned_repository_signer(self) -> None:
        config = ET.parse(ROOT / "NuGet.Config").getroot()
        source = config.find("./packageSources/add[@key='nuget.org']")
        mode = config.find("./config/add[@key='signatureValidationMode']")
        signer = config.find("./trustedSigners/repository[@name='nuget.org']")

        self.assertIsNotNone(source)
        assert source is not None
        self.assertEqual("https://api.nuget.org/v3/index.json", source.get("value"))
        self.assertIsNotNone(mode)
        assert mode is not None
        self.assertEqual("require", mode.get("value"))
        self.assertIsNotNone(signer)
        assert signer is not None
        self.assertEqual(source.get("value"), signer.get("serviceIndex"))
        certificates = config.findall("./trustedSigners/*/certificate")
        expected = {
            "1F4B311D9ACC115C8DC8018B5A49E00FCE6DA8E2855F9F014CA6F34570BC482D",
            "5A2901D6ADA3D18260B9C6DFE2133C95D74B9EEF6AE0E5DC334C8454D1477DF4",
            "0E5F38F57DC1BCC806D8494F4F90FBCEDD988B46760709CBEEC6F4219AA6157D",
            "B9752340121AB41446EEAB7484B7A8F176B54F3357CD601A4BE3DC7B1D08D11D",
            "566A31882BE208BE4422F7CFD66ED09F5D4524A5994F50CCC8B05EC0528C1353",
            "8D42EE008AB8FB204A8D06CE8A446BA6967BEF7966A996F1C62311B724C65B4C",
            "3F9001EA83C560D712C24CF213C3D312CB3BFF51EE89435D3430BD06B5D0EECE",
            "8983371A2FF43E674DD3179E22A70934BBB3243FB38DC2EF12C6030E85DBAA81",
            "D60F9A9BD35829CCF4684D4B1E0B62EB3D982FCD55159F337348BB18EA25B8A7",
            "AA12DA22A49BCE7D5C1AE64CC1F3D892F150DA76140F210ABD2CBFFCA2C18A27",
        }
        self.assertEqual(expected, {certificate.get("fingerprint") for certificate in certificates})
        for certificate in certificates:
            self.assertEqual("SHA256", certificate.get("hashAlgorithm"))
            self.assertRegex(certificate.get("fingerprint", ""), r"^[0-9A-F]{64}$")
            self.assertEqual("false", certificate.get("allowUntrustedRoot"))

    def test_dotnet_ci_uses_immutable_actions_service_sdk_and_packages(self) -> None:
        workflow = read(".github/workflows/dotnet.yml")

        self.assertNotRegex(workflow, r"uses:\s+[^\s]+@v\d+")
        self.assertRegex(workflow, r"actions/checkout@[0-9a-f]{40}\b")
        self.assertRegex(workflow, r"actions/setup-dotnet@[0-9a-f]{40}\b")
        self.assertRegex(workflow, r"image:\s+postgres:18@sha256:[0-9a-f]{64}\b")
        self.assertIn("dotnet-version: 10.0.110", workflow)
        self.assertIn("dotnet restore src/Miningcore.sln --locked-mode --configfile NuGet.Config", workflow)
        self.assertIn("dotnet publish src/Miningcore/Miningcore.csproj --no-restore", workflow)
        self.assertNotRegex(workflow, r"(?m)^\s{10,}[a-z0-9+.-]+\\?$")
        self.assertRegex(workflow, r"zlib1g-dev=1:1\.3\.dfsg-3\.1ubuntu2\.1")

    def test_ubuntu_build_inputs_pin_current_openssl_security_update(self) -> None:
        build = read("build-ubuntu-24.04.sh")
        dockerfile = read("Dockerfile")
        installer = read("contrib/install/install-ubuntu-24.04.sh")

        self.assertIn("libssl-dev 3.0.13-0ubuntu3.12", build)
        self.assertIn("libssl-dev=3.0.13-0ubuntu3.12", installer)
        self.assertEqual(2, dockerfile.count("https://snapshot.ubuntu.com/ubuntu/20260731T000000Z/"))
        self.assertIn("libssl-dev=3.0.13-0ubuntu3.12", dockerfile)
        self.assertIn("libssl3t64=3.0.13-0ubuntu3.12", dockerfile)
        self.assertNotIn("libssl3=3.0.13-0ubuntu3.11", dockerfile)

    def test_ubuntu_release_normalizes_build_paths_and_native_debug_metadata(self) -> None:
        build = read("build-ubuntu-24.04.sh")
        dockerfile = read("Dockerfile")

        self.assertIn("binutils 2.42-4ubuntu2.10", build)
        self.assertIn("binutils=2.42-4ubuntu2.10", dockerfile)
        self.assertIn("-p:Deterministic=true", build)
        self.assertIn("-p:ContinuousIntegrationBuild=true", build)
        self.assertIn('-p:PathMap="$BUILD_SOURCE=/src"', build)
        self.assertIn("strip --strip-debug --remove-section=.note.gnu.build-id", build)


class XelisWindowsTests(unittest.TestCase):
    def test_msbuild_uses_os_specific_xelis_artifacts_and_verifiers(self) -> None:
        project = ROOT / "src/Miningcore/Miningcore.csproj"
        ET.parse(project)
        text = project.read_text(encoding="utf-8")

        self.assertIn("verify-xelis-vendor.ps1", text)
        self.assertRegex(text, r"Condition=\"[^\"]*\$\(IsWindows\)[^\"]*\"")
        self.assertRegex(text, r"Condition=\"[^\"]*\$\(IsLinux\)[^\"]*\"")
        self.assertIn("xelishashv3.dll", text)
        self.assertIn("libxelishashv3.dll", text)
        self.assertIn("libxelishashv3.so", text)
        self.assertEqual(2, text.count("$([System.IO.Path]::Combine('$(PublishDir)', 'libxelishashv3."))

        verify_target = re.search(
            r'<Target Name="VerifyXelisHashV3Vendor".*?</Target>', text, re.DOTALL
        )
        self.assertIsNotNone(verify_target)
        assert verify_target is not None
        self.assertIn("powershell", verify_target.group(0).lower())
        self.assertIn("bash", verify_target.group(0).lower())

    def test_powershell_vendor_verifier_pins_commit_and_hashes(self) -> None:
        verifier = read("src/Native/libxelishashv3/verify-xelis-vendor.ps1")
        self.assertIn("148d3e946075eb6a43c082bc9766699248f55f5a", verifier)
        self.assertIn("c6003e07ca123a863a87543443640534847f10434b01e4d11bdf140a6953490e", verifier)
        self.assertIn("568cdaa8565d42a15dc6359f43d1b8904965aea6e481f163b72d37c79f3c4140", verifier)
        self.assertIn("Get-FileHash", verifier)

    def test_windows_release_has_exact_native_dll_allowlist(self) -> None:
        script = read("build-windows.bat")
        final_allowlist = re.search(
            r"\$expectedNative=@\((.*?)\); \$actualNative=",
            script,
            re.DOTALL | re.IGNORECASE,
        )
        self.assertIsNotNone(final_allowlist, "missing final publish DLL allowlist")
        assert final_allowlist is not None
        self.assertEqual(
            EXPECTED_WINDOWS_NATIVE,
            quoted_names(final_allowlist.group(1), "dll"),
        )
        self.assertIn("Get-ChildItem", script)
        self.assertIn("-File", script)
        self.assertIn("[Reflection.AssemblyName]::GetAssemblyName", script)
        self.assertIn("BadImageFormatException", script)


class Blake3NativePackagingTests(unittest.TestCase):
    def test_linux_blake3_paths_reject_non_x64_targets(self) -> None:
        project = read("src/Miningcore/Miningcore.csproj")
        build = read("build-ubuntu-24.04.sh")
        installer = read("contrib/install/install-ubuntu-24.04.sh")
        dockerfile = read("Dockerfile")

        self.assertIn("RejectUnsupportedLinuxArchitecture", project)
        self.assertIn("OSArchitecture)' != 'X64'", project)
        self.assertIn("require_amd64", build)
        self.assertIn("require_amd64", installer)
        self.assertEqual(2, dockerfile.count('test "$TARGETARCH" = amd64'))

    def test_package_native_assets_are_selected_and_flattened_explicitly(self) -> None:
        project = read("src/Miningcore/Miningcore.csproj")

        package = re.search(
            r'<PackageReference Include="blake3"[^>]*/>', project, re.IGNORECASE
        )
        self.assertIsNotNone(package, "missing Blake3 package reference")
        assert package is not None
        self.assertIn('ExcludeAssets="native"', package.group(0))
        self.assertIn('GeneratePathProperty="true"', package.group(0))
        self.assertIn(
            "$(Pkgblake3)/runtimes/linux-x64/native/libblake3_dotnet.so", project
        )
        self.assertIn(
            "$(Pkgblake3)/runtimes/win-x64/native/blake3_dotnet.dll", project
        )


class UnixReleaseTests(unittest.TestCase):
    def test_auxpow_intent_precedes_parent_and_parent_precedes_auxpow_rpc(self) -> None:
        manager = read("src/Miningcore/Blockchain/Bitcoin/BitcoinJobManager.cs")
        submit = manager[manager.index("public virtual async ValueTask<Share> SubmitShareAsync"):]
        submit = submit[:submit.index("\n        return share;")]

        prepare = submit.index("auxPowPrepareTask = auxPowCandidateSubmitter.PrepareAsync")
        parent_rpc = submit.index("await ExecuteParentRpcAfterDurableIntentAsync")
        auxpow_rpc = submit.index("await auxPowCandidateSubmitter.SubmitPreparedAsync")
        self.assertLess(prepare, parent_rpc)
        self.assertLess(parent_rpc, auxpow_rpc)

        barrier = manager[manager.index("internal static async Task<TResult> ExecuteParentRpcAfterDurableIntentAsync"):]
        barrier = barrier[:barrier.index("\n    public double ShareMultiplier")]
        self.assertLess(
            barrier.index("await durableIntentTask"),
            barrier.index("return await parentRpcAsync()"),
        )

    def test_upgrade_health_observes_first_payout_worker_cycle(self) -> None:
        installer = read("contrib/install/install-ubuntu-24.04.sh")
        payout_manager = read("src/Miningcore/Payments/PayoutManager.cs")
        schema = read("src/Miningcore/Persistence/Postgres/Scripts/createdb.sql")

        self.assertIn("payout_worker_cycles", schema)
        self.assertIn("observedpoolids TEXT[]", schema)
        self.assertIn("StartPayoutCycleAsync", payout_manager)
        self.assertIn("CompletePayoutCycleAsync", payout_manager)
        self.assertIn("observedPoolIds", payout_manager)
        self.assertIn("wait_for_completed_payout_cycle", installer)
        self.assertIn("array_to_string(observedpoolids, ',')", installer)
        self.assertIn(
            'wait_for_completed_payout_cycle "$db_name" '
            '"$UPGRADE_PAYOUT_CYCLE_BASELINE" "$expected_ids"',
            installer,
        )
        self.assertNotIn('sleep "$UPGRADE_HEALTH_OBSERVATION_SECONDS"', installer)

    def test_upgrade_health_accepts_only_the_exact_observed_pool_set(self) -> None:
        installer = ROOT / "contrib/install/install-ubuntu-24.04.sh"
        production_ids = "bch-nmc,digibyte,hypercoin,litecoincash,mflex"

        exact = subprocess.run(
            ["bash", "-c", f'''
source "{installer}"
sudo() {{ printf '%s\\n' '11|true|{production_ids}'; }}
wait_for_completed_payout_cycle miningcore 10 {production_ids}
'''],
            check=False,
            capture_output=True,
            text=True,
        )
        self.assertEqual(0, exact.returncode, exact.stderr)

        missing = subprocess.run(
            ["bash", "-c", f'''
source "{installer}"
sudo() {{ printf '%s\\n' '11|true|bch-nmc,digibyte,hypercoin,litecoincash'; }}
wait_for_completed_payout_cycle miningcore 10 {production_ids}
'''],
            check=False,
            capture_output=True,
            text=True,
        )
        self.assertNotEqual(0, missing.returncode)
        self.assertIn("did not observe the exact enabled pool set", missing.stderr)

        aliases = subprocess.run(
            ["bash", "-c", f'''
source "{installer}"
sudo() {{ printf '%s\\n' '11|true|bch,btc,fb,ltc,nexa'; }}
wait_for_completed_payout_cycle miningcore 10 {production_ids}
'''],
            check=False,
            capture_output=True,
            text=True,
        )
        self.assertNotEqual(0, aliases.returncode)
        self.assertIn("did not observe the exact enabled pool set", aliases.stderr)

    def test_upgrade_restart_intent_is_durable_and_reconciled(self) -> None:
        installer = read("contrib/install/install-ubuntu-24.04.sh")
        completion = installer[installer.index("complete_committed_upgrade() {"):
            installer.index("\ncomplete_committed_install() {")]
        phase = completion.index("record_transaction_state phase services-starting\n")
        uninhibit = completion.index("remove_install_start_pending", phase)
        start = completion.index("start_miningcore_after_commit")
        self.assertLess(phase, uninhibit)
        self.assertLess(uninhibit, start)
        self.assertIn("services-starting", installer[installer.index("resume_committed_install() {"):])

        finalization = installer[installer.index("finalize_committed_upgrade() {"):
            installer.index("\ncomplete_committed_upgrade() {")]
        final_render = finalization.index("publish_final_upgrade_config")
        final_phase = finalization.index("record_transaction_state phase final-services-starting")
        final_uninhibit = finalization.index("remove_install_start_pending", final_phase)
        final_start = finalization.index("start_miningcore_after_commit", final_uninhibit)
        final_activation = finalization.index("activate_committed_upgrade_config", final_start)
        self.assertNotIn("stop_miningcore_for_upgrade", finalization)
        self.assertLess(final_render, final_phase)
        self.assertLess(final_phase, final_uninhibit)
        self.assertLess(final_uninhibit, final_start)
        self.assertLess(final_start, final_activation)
        recovery = installer[installer.index("recover_install_transaction() {"):
            installer.index("\nprint_summary() {")]
        for phase_name in ("services-starting", "final-config-pending",
                           "final-config-published", "final-services-starting"):
            self.assertIn(phase_name, recovery)

    def test_upgrade_stages_distinct_durable_health_and_final_configs(self) -> None:
        installer = read("contrib/install/install-ubuntu-24.04.sh")
        render = installer[installer.index("render_upgrade_miningcore_config() {"):
            installer.index("\nupgrade_postgres_schema() {")]
        self.assertIn('"health"', render)
        self.assertIn('"final"', render)
        self.assertIn("upgrade-final-config", render)
        self.assertIn("sync -f", render)
        self.assertIn("UPGRADE_FINAL_CONFIG_SHA256", installer)

        completion = installer[installer.index("complete_committed_upgrade() {"):
            installer.index("\ncomplete_committed_install() {")]
        self.assertIn(
            "target['auxPow']['fbFirstPayouts']['enabled'] is not False",
            completion,
        )
        self.assertLess(completion.index("wait_for_completed_payout_cycle"),
                        completion.rindex("finalize_committed_upgrade"))
        finalization = installer[installer.index("finalize_committed_upgrade() {"):
            installer.index("\ncomplete_committed_upgrade() {")]
        self.assertLess(finalization.index("publish_final_upgrade_config"),
                        finalization.index("discard_install_journal"))

        start_function = installer[installer.index("start_miningcore_after_commit() {"):
            installer.index("\nstart_maintenance_after_commit() {")]
        self.assertIn("miningcore_release_is_active", start_function)
        self.assertLess(start_function.index("miningcore_release_is_active"),
            start_function.index("systemctl restart miningcore"))

    def test_upgrade_candidate_requires_external_release_signature(self) -> None:
        installer = read("contrib/install/install-ubuntu-24.04.sh")
        self.assertIn("MININGCORE-RELEASE-ATTESTATION", installer)
        self.assertIn("MININGCORE-RELEASE-ATTESTATION.sig", installer)
        self.assertIn("/etc/aalnase-pool-installer/release-allowed-signers", installer)
        self.assertIn("ssh-keygen -Y verify", installer)
        self.assertIn("mflex-miningcore-release", installer)

    def test_committed_release_process_is_reconciled_without_second_restart(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            release = root / "release"
            fake_bin = root / "bin"
            release.mkdir()
            fake_bin.mkdir()
            executable = release / "Miningcore"
            shutil.copy2("/bin/sleep", executable)
            process = subprocess.Popen([str(executable), "30"])
            try:
                log = root / "systemctl.log"
                systemctl = fake_bin / "systemctl"
                systemctl.write_text("""#!/usr/bin/env bash
printf '%s\\n' "$*" >> "$SYSTEMCTL_LOG"
case "$1" in
  is-active) exit 0 ;;
  show) printf '%s\\n' "$MININGCORE_TEST_PID" ;;
  *) exit 0 ;;
esac
""", encoding="utf-8")
                systemctl.chmod(0o755)
                curl = fake_bin / "curl"
                curl.write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
                curl.chmod(0o755)
                env = os.environ.copy()
                env.update({
                    "PATH": f"{fake_bin}:{env['PATH']}",
                    "SYSTEMCTL_LOG": str(log),
                    "MININGCORE_TEST_PID": str(process.pid),
                })
                result = subprocess.run(
                    ["bash", "-c", 'source "$1"; start_miningcore_after_commit "$2"',
                     "bash", str(INSTALLER), str(release)],
                    env=env, capture_output=True, text=True, check=False)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertNotIn("restart miningcore", log.read_text(encoding="utf-8"))
            finally:
                process.terminate()
                process.wait(timeout=5)

    def test_release_envelope_separately_binds_canonical_source_and_source_archive(self) -> None:
        installer = read("contrib/install/install-ubuntu-24.04.sh")
        self.assertIn("EXPECTED_UPGRADE_SOURCE_ARCHIVE_SHA256", installer)
        self.assertIn('sha256sum -- "$source_archive"', installer)

        spec = importlib.util.spec_from_file_location(
            "release_prevalidator", ROOT / "contrib/install/prevalidate-release-archives.py")
        assert spec is not None and spec.loader is not None
        module = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = module
        spec.loader.exec_module(module)
        expected = {
            "source_sha256": "a" * 64,
            "source_head": "b" * 40,
            "source_archive_sha256": "c" * 64,
            "candidate_sha256": "d" * 64,
            "manifest_sha256": "e" * 64,
            "source_inventory_sha256": "f" * 64,
            "production_inventory_sha256": "1" * 64,
        }
        old_fields = ("source_sha256", "source_head", "candidate_sha256", "manifest_sha256",
                      "source_inventory_sha256", "production_inventory_sha256")
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            envelope = root / "release-envelope"
            signature = root / "release-envelope.sig"
            trust = root / "allowed-signers"
            envelope.write_text("".join(f"{field}={expected[field]}\n" for field in old_fields),
                                encoding="utf-8")
            signature.write_text("invalid", encoding="utf-8")
            trust.write_text("invalid", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "release envelope mismatch"):
                module.verify_release_envelope(envelope, signature, trust, expected)

    def test_release_attestation_signature_is_executably_verified(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            candidate = root / "candidate"
            candidate.mkdir()
            key = root / "release-key"
            subprocess.run(["ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", str(key)],
                           check=True)
            allowed = root / "allowed-signers"
            allowed.write_text(
                f"mflex-release {key.with_suffix('.pub').read_text(encoding='utf-8')}",
                encoding="utf-8")
            allowed.chmod(0o600)
            attestation = candidate / "MININGCORE-RELEASE-ATTESTATION"
            attestation.write_text(
                "source_sha256=" + "a" * 64 + "\nsource_head=" + "b" * 40 +
                "\nmanifest_sha256=" + "c" * 64 + "\n", encoding="utf-8")
            subprocess.run([
                "ssh-keygen", "-Y", "sign", "-f", str(key), "-n",
                "mflex-miningcore-release", str(attestation)], check=True,
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            command = ["bash", "-c", 'source "$1"; verify_release_attestation "$2" "$3"',
                       "bash", str(INSTALLER), str(candidate), str(allowed)]
            valid = subprocess.run(command, capture_output=True, text=True, check=False)
            self.assertEqual(0, valid.returncode, valid.stderr)
            attestation.write_text("tampered\n", encoding="utf-8")
            invalid = subprocess.run(command, capture_output=True, text=True, check=False)
            self.assertNotEqual(0, invalid.returncode)

    def test_ubuntu_entrypoints_require_exact_2404_before_work(self) -> None:
        build = read("build-ubuntu-24.04.sh")
        webui = read("contrib/install/install-webui-static.sh")

        for script in (build, webui):
            self.assertIn('"${ID:-}" != "ubuntu"', script)
            self.assertIn('"${VERSION_ID:-}" != "24.04"', script)
            self.assertIn("requires exactly Ubuntu 24.04", script)

    def test_publish_uses_fresh_staging_and_rollback_rename(self) -> None:
        script = read("build-ubuntu-24.04.sh")
        self.assertRegex(script, r"mktemp -d .*stage")
        self.assertNotRegex(script, r"dotnet publish[^\n]* -o \"\$OUTPUT\"")
        self.assertRegex(script, r"dotnet publish[^\n]* -o \"\$STAGE\"")
        self.assertIn('readonly ROLLBACK="${OUTPUT}.previous"', script)
        self.assertIn("RENAME_EXCHANGE = 2", script)
        self.assertIn('PREVIOUS_RELEASE="$STAGE"', script)
        self.assertIn('mv -T -- "$PREVIOUS_RELEASE" "$ROLLBACK"', script)
        self.assertIn('mv -T -- "$STAGE" "$OUTPUT"', script)

    def test_publish_fsyncs_payload_and_each_namespace_transition(self) -> None:
        script = read("build-ubuntu-24.04.sh")
        publication = script[script.index('if [[ -e "$OUTPUT"'):]

        self.assertIn('find "$STAGE" -xdev -type f -exec sync -f -- {} +', script)
        self.assertIn('sync -f -- "$STAGE"', script)
        self.assertGreaterEqual(
            publication.count('sync -f -- "$OUTPUT_PARENT"'),
            4,
            "removing rollback, exchange, rollback rename, and first publish must each be durable",
        )

    def test_standalone_publish_binds_reviewed_source_and_payload(self) -> None:
        script = read("build-ubuntu-24.04.sh")

        self.assertIn('MININGCORE_SOURCE_SHA256="${MININGCORE_SOURCE_SHA256:-}"', script)
        self.assertIn('[[ ! "$MININGCORE_SOURCE_SHA256" =~ ^[0-9a-f]{64}$ ]]', script)
        self.assertGreaterEqual(script.count("canonical_source_sha256"), 4)
        self.assertIn("--write-build-inventory", script)
        self.assertIn("--portable-inventory", script)
        self.assertIn('tar -C "$ROOT" --null --no-recursion', script)
        self.assertIn('tar -C "$BUILD_SOURCE" -xf -', script)
        self.assertIn('cd -- "$BUILD_SOURCE"', script)
        self.assertIn('source_sha256_after_copy="$(canonical_source_sha256)"', script)
        self.assertIn('source_sha256_after_build="$(canonical_source_sha256)"', script)
        self.assertIn("-p:DisableGitVersionTask=true", script)
        self.assertIn('-p:RepositoryCommit="$source_head"', script)
        self.assertIn('-p:InformationalVersion="1.0.0.0-reviewed.$source_head"', script)
        self.assertIn("MININGCORE-PROVENANCE", script)
        self.assertIn('source_sha256=$source_sha256', script)
        self.assertIn('portable_source_sha256=$copied_portable_source_sha256', script)
        self.assertIn("PAYLOAD-SHA256SUMS", script)
        self.assertIn('sha256sum --check PAYLOAD-SHA256SUMS', script)

    def test_exchange_relinquishes_cleanup_ownership_before_fallible_work(self) -> None:
        script = read("build-ubuntu-24.04.sh")
        exchange_end = script.index("\nPY\n", script.index("RENAME_EXCHANGE = 2")) + len("\nPY\n")
        rollback_move = script.index('mv -T -- "$PREVIOUS_RELEASE" "$ROLLBACK"', exchange_end)
        transition = script[exchange_end:rollback_move]

        self.assertIn('PREVIOUS_RELEASE="$STAGE"', transition)
        self.assertIn('STAGE=""', transition)
        self.assertLess(transition.index('STAGE=""'), transition.index('sync -f -- "$OUTPUT_PARENT"'))

    def test_legacy_release_restore_replaces_active_symlink_and_is_idempotent(self) -> None:
        installer = read("contrib/install/install-ubuntu-24.04.sh")
        start = installer.index("restore_release_link() {")
        end = installer.index("\nremove_pending_release() {", start)
        function = installer[start:end]

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            legacy = root / "legacy"
            active = root / "active"
            pending = root / "pending"
            legacy.mkdir()
            pending.mkdir()
            (legacy / "legacy-marker").write_text("old", encoding="utf-8")
            active.symlink_to(pending)

            command = function + '\nrestore_release_link "$1" "" "$2"\n'
            first = subprocess.run(
                ["bash", "-c", command, "restore-probe", str(active), str(legacy)],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, first.returncode, first.stderr)
            self.assertTrue(active.is_dir())
            self.assertFalse(active.is_symlink())
            self.assertEqual("old", (active / "legacy-marker").read_text(encoding="utf-8"))
            self.assertFalse(legacy.exists())

            second = subprocess.run(
                ["bash", "-c", command, "restore-probe", str(active), str(legacy)],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, second.returncode, second.stderr)
            self.assertEqual("old", (active / "legacy-marker").read_text(encoding="utf-8"))

    def test_pending_release_cleanup_is_idempotent_after_interrupted_rollback(self) -> None:
        installer = read("contrib/install/install-ubuntu-24.04.sh")
        start = installer.index("remove_pending_release() {")
        end = installer.index("\nrestore_unit_state() {", start)
        function = installer[start:end]

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            pending = root / ".staging.reviewed"
            command = function + '\nremove_pending_release "$1" "$2"\n'

            missing = subprocess.run(
                ["bash", "-c", command, "remove-probe", str(pending), str(root)],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, missing.returncode, missing.stderr)

            pending.mkdir()
            present = subprocess.run(
                ["bash", "-c", command, "remove-probe", str(pending), str(root)],
                check=False,
                capture_output=True,
                text=True,
            )
            self.assertEqual(0, present.returncode, present.stderr)
            self.assertFalse(pending.exists())

    def test_staging_validation_checks_files_links_modes_and_exact_so_inventory(self) -> None:
        script = read("build-ubuntu-24.04.sh")
        expected_block = re.search(
            r"EXPECTED_NATIVE_SO=\((.*?)\n\)", script, re.DOTALL
        )
        self.assertIsNotNone(expected_block, "missing native .so allowlist")
        assert expected_block is not None
        self.assertEqual(EXPECTED_LINUX_NATIVE, quoted_names(expected_block.group(1), "so"))
        self.assertRegex(script, r"find .* -type f")
        self.assertRegex(script, r"stat -c ['\"]?%h['\"]? --")
        self.assertRegex(script, r"0x\$[A-Za-z_]+\s*&\s*06000")
        self.assertIn("diff -u", script)

    def test_other_unix_entrypoints_do_not_publish_directly(self) -> None:
        for name in (
            "build-debian-11.sh",
            "build-debian-12.sh",
            "build-ubuntu-20.04.sh",
            "build-ubuntu-21.04.sh",
            "build-ubuntu-22.04.sh",
        ):
            with self.subTest(name=name):
                self.assertNotIn("dotnet publish", read(name))

    def test_installer_binds_miningcore_release_to_reviewed_source_and_payload(self) -> None:
        script = read("contrib/install/install-ubuntu-24.04.sh")

        self.assertIn("MININGCORE_SOURCE_SHA256", script)
        self.assertGreaterEqual(script.count("canonical_miningcore_source_sha256"), 4)
        self.assertLess(
            script.index('actual_source_sha256="$(canonical_miningcore_source_sha256)"'),
            script.rindex("  install_base_packages\n"),
        )
        self.assertIn("--write-build-inventory", script)
        self.assertIn("MININGCORE-PROVENANCE", script)
        self.assertIn("PAYLOAD-SHA256SUMS", script)
        self.assertIn("-p:DisableGitVersionTask=true", script)
        self.assertIn('-p:RepositoryCommit="$source_head"', script)
        self.assertIn('-p:InformationalVersion="1.0.0.0-reviewed.$source_head"', script)
        self.assertIn('source_sha256=$source_sha256', script)
        self.assertIn('portable_source_sha256=$copied_portable_source_sha256', script)
        self.assertIn('source_sha256_after_copy="$(canonical_miningcore_source_sha256)"', script)
        self.assertIn('sha256sum --check', script)


class ReadmeSupplyChainTests(unittest.TestCase):
    def test_readme_never_recommends_mutable_host_package_installation(self) -> None:
        readme = read("README.md")
        self.assertNotIn("sudo apt update", readme)
        self.assertNotIn("sudo apt install", readme)
        self.assertIn("immutable signed snapshot", readme)

    def test_python_cache_artifacts_are_ignored(self) -> None:
        gitignore = read(".gitignore")
        self.assertIn("__pycache__/", gitignore)
        self.assertIn("*.py[cod]", gitignore)

    def test_source_checkout_is_immutable(self) -> None:
        readme = read("README.md")
        self.assertNotRegex(readme, r"git clone[^\n]*(?:-b|--branch)\s+main")
        self.assertIn("${SOURCE_COMMIT:?Set SOURCE_COMMIT", readme)
        self.assertIn("*[!0-9a-fA-F]*", readme)
        self.assertIn('git checkout --detach "$SOURCE_COMMIT"', readme)
        self.assertIn('test "$(git rev-parse HEAD)" = "$SOURCE_COMMIT"', readme)

    def test_cosign_identity_pins_release_workflow_and_tag_ref(self) -> None:
        readme = read("README.md")
        self.assertNotIn("--certificate-identity-regexp", readme)
        self.assertIn(
            "--certificate-identity "
            '"https://github.com/Aalnase/miningcore-ubuntu24-mflex-webui/'
            '.github/workflows/docker-publish.yml@refs/tags/${RELEASE_TAG}"',
            readme,
        )
        self.assertRegex(readme, r"RELEASE_TAG=v[0-9]+\.[0-9]+\.[0-9]+[-A-Za-z0-9.]*")


if __name__ == "__main__":
    unittest.main(verbosity=2)

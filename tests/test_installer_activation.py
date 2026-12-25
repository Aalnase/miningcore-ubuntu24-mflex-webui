"""Exercise the installer activation request without network or privileged setup."""

import json
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
INSTALLER = ROOT / 'contrib/install/install-ubuntu-24.04.sh'
PROGRAM = ROOT / 'src/Miningcore/Program.cs'


class InstallerActivationTests(unittest.TestCase):
    def test_activation_sends_bootstrap_pair_under_server_header(self):
        header, = re.findall(r'options\.HeaderName\s*=\s*"([^"]+)"', PROGRAM.read_text())
        self.assertEqual(header, 'X-Miningcore-Antiforgery')
        script = r'''
source "$1"
UPGRADE_FINAL_CONFIG_SHA256=$(printf 'a%.0s' {1..64})
curl() {
    case "${!#}" in
        http://127.0.0.1:4000/api/admin/antiforgery/token)
            printf '%s' '{"cookieName":"Miningcore-Antiforgery","cookieToken":"cookie_0123456789012345","requestToken":"request_0123456789012345"}' ;;
        http://127.0.0.1:4000/api/admin/upgrade/activate-committed-config)
            printf '%s\0' "$@" >> post.args
            printf '{"configSha256":"%s","paymentProcessingEnabledPoolIds":[],"fbEnabledPoolIds":[]}' "$UPGRADE_FINAL_CONFIG_SHA256" ;;
        *) return 1 ;;
    esac
}
python3() {
    if [[ $1 == - && $2 == /etc/miningcore/config.json ]]; then
        command python3 - config.json "${@:3}"
    else
        command python3 "$@"
    fi
}
activate_committed_upgrade_config
'''
        with tempfile.TemporaryDirectory() as directory:
            work = Path(directory)
            (work / 'config.json').write_text('{"pools":[]}')
            result = subprocess.run(['bash', '-c', script, 'test', str(INSTALLER)],
                                    cwd=work, capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stderr)
            args = (work / 'post.args').read_bytes().decode().split('\0')
        self.assertCountEqual([args[i + 1] for i, arg in enumerate(args) if arg == '-H'], [
            'Cookie: Miningcore-Antiforgery=cookie_0123456789012345',
            f'{header}: request_0123456789012345',
            'Content-Type: application/json',
        ])
        self.assertEqual(json.loads(args[args.index('--data-binary') + 1]), {'configSha256': 'a' * 64})


if __name__ == '__main__':
    unittest.main()

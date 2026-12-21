"""Generate the deployment diff from a verified npm tarball and a patched server build."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import subprocess
import tarfile
import tempfile

REMOTE = Path(__file__).resolve().parents[1]/'src/SafeCode.Core/Remote'
FILES = ('providers/list/claude/claude-models.provider.js',
         'providers/list/claude/claude-runtime.provider.js',
         'providers/services/sessions.service.js',
         'websocket/services/chat-websocket.service.js')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('tarball', type=Path)
    parser.add_argument('modules', type=Path, help='patched dist-server/server/modules')
    args = parser.parse_args()
    package = json.loads((REMOTE/'cloudcli-lock.json').read_bytes())['packages']['node_modules/@cloudcli-ai/cloudcli']
    digest = base64.b64encode(hashlib.sha512(args.tarball.read_bytes()).digest()).decode()
    if 'sha512-'+digest != package['integrity']:
        raise SystemExit('Unexpected npm package')
    with tempfile.TemporaryDirectory() as directory, tarfile.open(args.tarball, 'r:gz') as original:
        for name in FILES:
            before = original.extractfile('package/dist-server/server/modules/'+name).read()
            after = (args.modules/name).read_bytes().replace(b'\r\n', b'\n')
            for prefix, data in [('stock', before), ('fork', after)]:
                path = Path(directory)/prefix/name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(data)
            print(name, hashlib.sha256(before).hexdigest(), hashlib.sha256(after).hexdigest())
        diff = subprocess.run(['git', '-c', 'core.autocrlf=false', 'diff', '--no-index',
                               '--no-ext-diff', '--no-prefix', '--', 'stock', 'fork'],
                              cwd=directory, stdout=subprocess.PIPE)
        if diff.returncode != 1 or diff.stdout.count(b'diff --git ') != len(FILES):
            raise SystemExit(f'Expected exactly {len(FILES)} modified modules')
        (REMOTE/'cloudcli-fork.patch').write_bytes(diff.stdout)
        print('patch', hashlib.sha256(diff.stdout).hexdigest())


if __name__ == '__main__':
    main()

"""Build Java-17-compatible Agent with JDK 17+; no network dependencies. Intermediates stay in scratch/temp."""
import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile

parser = argparse.ArgumentParser()
parser.add_argument('--output', type=Path, default=Path(__file__).resolve().parents[2] / 'Plain Craft Launcher 2/Resources/pcl-moon-startup-agent.jar')
parser.add_argument('--javac', default=shutil.which('javac'))
args = parser.parse_args()
if not args.javac:
    raise SystemExit('JDK 17+ javac is required')
sources = Path(__file__).parent / 'src/pclmoon/startup'
native = Path(__file__).parent / 'native'
notices = Path(__file__).parent / 'THIRD-PARTY-NOTICES.md'
def bootstrap(file):
    return file.name.startswith(('NegativeCache', 'ForgeDirectRead', 'Mmcss$')) or file.name == 'Mmcss.class'
def meta(path):
    data = path.read_bytes()
    return hashlib.sha256(data).hexdigest()[:16], len(data)
for arch in ('windows-x64', 'windows-arm64'):
    if not (native / arch / 'mmcss.dll').is_file():
        raise SystemExit('Run tools/startup-agent/native/build.py before packaging: missing ' + arch)
with tempfile.TemporaryDirectory(prefix='pcl-moon-startup-build-', dir=os.environ.get('PI_SCRATCH_DIR')) as temp:
    work = Path(temp)
    bootstrap_classes = work / 'bootstrap-classes'
    bootstrap_classes.mkdir()
    bootstrap_sources = [sources / name for name in ('NegativeCache.java', 'ForgeDirectRead.java', 'Mmcss.java')]
    javac_base = [args.javac, '-encoding', 'UTF-8', '-source', '17', '-target', '17',
        '--add-exports', 'java.base/jdk.internal.org.objectweb.asm=ALL-UNNAMED',
        '--add-exports', 'java.base/jdk.internal.org.objectweb.asm.tree=ALL-UNNAMED']
    subprocess.run([*javac_base, '-d', str(bootstrap_classes), *map(str, bootstrap_sources)], check=True)
    helper = work / 'bootstrap-helper.jar'
    with zipfile.ZipFile(helper, 'w', zipfile.ZIP_DEFLATED) as jar:
        for file in sorted((bootstrap_classes / 'pclmoon/startup').glob('*.class')):
            if bootstrap(file):
                jar.write(file, file.relative_to(bootstrap_classes).as_posix())
    helper_tag, helper_size = meta(helper)
    x64_tag, x64_size = meta(native / 'windows-x64/mmcss.dll')
    arm64_tag, arm64_size = meta(native / 'windows-arm64/mmcss.dll')
    generated = work / 'generated/pclmoon/startup/BuildMeta.java'
    generated.parent.mkdir(parents=True)
    generated.write_text(
        'package pclmoon.startup;\n\n'
        'final class BuildMeta {\n'
        f'    static final String HELPER_TAG = "{helper_tag}";\n'
        f'    static final long HELPER_SIZE = {helper_size}L;\n'
        f'    static final String MMCSS_X64_TAG = "{x64_tag}";\n'
        f'    static final long MMCSS_X64_SIZE = {x64_size}L;\n'
        f'    static final String MMCSS_ARM64_TAG = "{arm64_tag}";\n'
        f'    static final long MMCSS_ARM64_SIZE = {arm64_size}L;\n\n'
        '    private BuildMeta() {}\n'
        '}\n', encoding='UTF-8')
    classes = work / 'classes'
    classes.mkdir()
    subprocess.run([*javac_base, '-d', str(classes),
        *map(str, sorted(sources.glob('*.java'))), str(generated)], check=True)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(args.output, 'w', zipfile.ZIP_DEFLATED) as jar:
        jar.writestr('META-INF/MANIFEST.MF', 'Manifest-Version: 1.0\nPremain-Class: pclmoon.startup.StartupAgent\nCan-Retransform-Classes: true\n\n')
        jar.write(helper, 'bootstrap-helper.jar')
        jar.write(notices, 'META-INF/MinecraftMMCSS-LICENSE.txt')
        for arch in ('windows-x64', 'windows-arm64'):
            jar.write(native / arch / 'mmcss.dll', 'native/' + arch + '/mmcss.dll')
        for file in sorted(classes.rglob('*.class')):
            if not bootstrap(file):
                jar.write(file, file.relative_to(classes).as_posix())
print('Built', args.output)

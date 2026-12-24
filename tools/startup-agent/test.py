"""Compile and run startup Agent regression fixtures; all generated data stays in scratch/temp."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile

parser = argparse.ArgumentParser()
parser.add_argument('--java', default=shutil.which('java'))
parser.add_argument('--agent', type=Path, default=Path(__file__).resolve().parents[2] / 'Plain Craft Launcher 2/Resources/pcl-moon-startup-agent.jar')
a = parser.parse_args()
if not a.java:
    parser.error('JDK 17 or 21 is required')
java = Path(a.java)
javac = java.with_name('javac.exe' if os.name == 'nt' else 'javac')
sources = Path(__file__).parent / 'test'
scratch = os.environ.get('PI_SCRATCH_DIR') or str(Path(__file__).resolve().parents[2] / 'artifacts/test/startup-agent')
Path(scratch).mkdir(parents=True, exist_ok=True)
with tempfile.TemporaryDirectory(prefix='pcl-moon-loader-tests-', dir=scratch) as temp:
    work = Path(temp)
    classes = work / 'classes'
    classes.mkdir()
    subprocess.run([str(javac), '-encoding', 'UTF-8',
        '--add-exports', 'java.base/jdk.internal.org.objectweb.asm=ALL-UNNAMED',
        '--add-exports', 'java.base/jdk.internal.org.objectweb.asm.tree=ALL-UNNAMED',
        '-d', str(classes), *map(str, sorted(sources.rglob('*.java')))], check=True)
    fixture = work / 'boundary-agent.jar'
    with zipfile.ZipFile(fixture, 'w', zipfile.ZIP_DEFLATED) as jar:
        jar.writestr('META-INF/MANIFEST.MF', 'Manifest-Version: 1.0\nPremain-Class: AgentBoundaryTest\nCan-Retransform-Classes: true\n\n')
        for file in classes.glob('AgentBoundaryTest*.class'):
            jar.write(file, file.name)
    # Run against a scratch copy: the agent writes its helper JAR beside the agent file,
    # and the shipped Resources directory must stay clean.
    agent = work / 'agent' / a.agent.name
    agent.parent.mkdir()
    shutil.copy2(a.agent.resolve(), agent)
    def run(test, mode, flags=(), pre_agent=False, extra_args=(), mmcss=False):
        directory = work / (test + '-' + mode)
        directory.mkdir()
        command = [str(java)]
        if pre_agent:
            command += ['-javaagent:' + str(fixture) + '=' + str(directory)]
        command += ['-javaagent:' + str(agent), '-Djava.io.tmpdir=' + str(directory), *flags,
                    '-cp', str(classes), test, str(directory), *extra_args]
        if not mmcss: command.insert(1, '-Dpclmoon.startup.mmcss.disabled=true')
        print('TEST', test, mode, flush=True)
        subprocess.run(command, check=True, timeout=35)
    for test in ('LookupTest', 'ClassPathCacheTest'):
        run(test, 'enabled', ['-Dpclmoon.startup.metrics=true'])
        run(test, 'classpath-off', ['-Dpclmoon.startup.classpathCache.disabled=true'])
        run(test, 'all-off', ['-Dpclmoon.startup.disabled=true'])
    run('AgentBoundaryTest', 'agent-order', ['-Dpclmoon.startup.metrics=true'], pre_agent=True)
    run('TimeoutTest', 'timer', ['-Dpclmoon.startup.durationMs=1000'])
    # Second run must reuse the same content-named helper beside the agent, not create another.
    asm_exports = ['--add-exports', 'java.base/jdk.internal.org.objectweb.asm=ALL-UNNAMED',
                   '--add-exports', 'java.base/jdk.internal.org.objectweb.asm.tree=ALL-UNNAMED']
    run('ForgeDirectReadTest', 'gating', [*asm_exports, '-Dpclmoon.startup.metrics=true', '-Xverify:all'],
        extra_args=[str(agent)])
    run('ForgeDirectReadTest', 'gating-again', [*asm_exports, '-Dpclmoon.startup.metrics=true', '-Xverify:all'],
        extra_args=[str(agent)])
    run('ForgeDirectReadTest', 'jdk-lookup-off', [*asm_exports, '-Dpclmoon.startup.jdkLookup.disabled=true', '-Dpclmoon.startup.metrics=true', '-Xverify:all'],
        extra_args=[str(agent)])
    run('ForgeFastReadTest', 'direct-read', ['-Dpclmoon.startup.metrics=true', '-Xverify:all'])
    run('ForgeFastReadTest', 'metrics-off', ['-Xverify:all'])
    run('ForgeFastReadTest', 'forge-cache-off', ['-Dpclmoon.startup.forgeCache.disabled=true', '-Xverify:all'])
    run('ForgeFastReadTest', 'forge-fast-read-off', ['-Dpclmoon.startup.forgeFastRead.disabled=true', '-Xverify:all'])
    run('IndexBuildTest', 'index-build', ['-Dpclmoon.startup.metrics=true', '-Xverify:all'])
    windows = os.name == 'nt'
    run('MmcssTest', 'native-on', ['-Xverify:all'], extra_args=['on' if windows else 'off'], mmcss=True)
    run('MmcssTest', 'native-off', ['-Dpclmoon.startup.mmcss.disabled=true', '-Xverify:all'], extra_args=['off'], mmcss=True)
    run('MmcssTest', 'agent-off', ['-Dpclmoon.startup.disabled=true', '-Xverify:all'], extra_args=['off'], mmcss=True)
    run('MmcssTest', 'non-windows', ['-Dos.name=Linux', '-Xverify:all'], extra_args=['off'], mmcss=True)
    run('MmcssTest', 'forge-off', ['-Dpclmoon.startup.forgeCache.disabled=true', '-Xverify:all'],
        extra_args=['on' if windows else 'off'], mmcss=True)
    missing = work / 'missing-native.jar'
    with zipfile.ZipFile(agent) as source, zipfile.ZipFile(missing, 'w', zipfile.ZIP_DEFLATED) as output:
        for item in source.infolist():
            if not item.filename.startswith('native/'): output.writestr(item, source.read(item))
    agent = missing
    run('MmcssTest', 'missing-native', ['-Xverify:all'], extra_args=['off'], mmcss=True)
print('PASS: all 22 startup-agent regression modes')

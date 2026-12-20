"""python tools/build_portable.py <output folder>  -> FaceGallery-portable.zip: the app with its own Python, nothing to install.

Copies the Python that runs this script (python.org 3.12, 64-bit) and the packages the app needs. python.exe keeps its
signature, which is what lets it start where Windows blocks unsigned programs."""
import importlib.metadata as md
import os
import re
import shutil
import sys
import zipfile

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PACKAGES = ['opencv-python-headless', 'onnxruntime', 'av', 'numpy', 'pillow', 'flask']
SKIP_LIB = {'site-packages', 'test', 'idlelib', 'ensurepip', 'lib2to3', 'turtledemo', 'venv', '__pycache__'}
# Microsoft's C++ runtime, which onnxruntime needs and a fresh Windows may lack.
RUNTIME = ['msvcp140.dll', 'msvcp140_1.dll', 'vcruntime140.dll', 'vcruntime140_1.dll']
LAUNCHER = r'''@echo off
chcp 65001 >nul
if not exist "%~dp0python\pythonw.exe" (
  echo יש לחלץ קודם את כל קובץ ה-ZIP לתיקייה, ואז להפעיל משם.
  pause
  exit /b 1
)
if exist "%~dp0data\" set "FACEGALLERY_DATA=%~dp0data"
start "" "%~dp0python\pythonw.exe" "%~dp0run.pyw"
'''


def with_dependencies(names):
    found, todo = {}, list(names)
    while todo:
        key = re.sub(r'[-_.]+', '-', todo.pop()).lower()
        if key in found:
            continue
        found[key] = d = md.distribution(key)
        for r in d.requires or []:
            spec, _, marker = r.partition(';')
            if 'extra' not in marker and 'python_version < ' not in marker and 'python_version<' not in marker:
                todo.append(re.match(r'[\w.-]+', spec)[0])
    return [*found.values(), md.distribution('colorama')]  # click uses colorama on Windows


def build(out):
    app = os.path.join(out, 'FaceGallery')
    shutil.rmtree(app, ignore_errors=True)
    py, base = os.path.join(app, 'python'), sys.base_prefix
    no_cache = shutil.ignore_patterns('__pycache__', '*.pyc')  # compiled files carry the paths of this computer
    os.makedirs(py)
    for f in ('python.exe', 'pythonw.exe', 'python3.dll', 'python312.dll', 'LICENSE.txt'):
        shutil.copy2(os.path.join(base, f), py)
    for f in RUNTIME:
        shutil.copy2(os.path.join(os.environ['SystemRoot'], 'System32', f), py)
    shutil.copytree(os.path.join(base, 'DLLs'), os.path.join(py, 'DLLs'), ignore=shutil.ignore_patterns('__pycache__', '_test*', '*.ico', '*.cat'))
    shutil.copytree(os.path.join(base, 'Lib'), os.path.join(py, 'Lib'), ignore=lambda d, names: SKIP_LIB & set(names) if d == os.path.join(base, 'Lib') else no_cache(d, names))
    shutil.copytree(os.path.join(base, 'tcl'), os.path.join(py, 'tcl'), ignore=shutil.ignore_patterns('*.lib', '*.sh', 'demos', 'nmake'))
    site = os.path.join(py, 'Lib', 'site-packages')
    for d in with_dependencies(PACKAGES):
        print(d.name, d.version)
        for f in d.files:
            parts = f.parts
            if '..' in parts or '__pycache__' in parts or 'tests' in parts or f.name in ('direct_url.json', 'INSTALLER', 'REQUESTED'):
                continue
            target = os.path.join(site, *parts)
            os.makedirs(os.path.dirname(target), exist_ok=True)
            shutil.copy2(f.locate(), target)
    # With this file Python looks only here, never at another Python on the computer.
    with open(os.path.join(py, 'python312._pth'), 'w') as fh:
        fh.write('Lib\nDLLs\nLib\\site-packages\n')
    for d in ('gallery', 'models'):
        shutil.copytree(os.path.join(HERE, d), os.path.join(app, d), ignore=no_cache)
    for f in ('run.pyw', 'README.md'):
        shutil.copy2(os.path.join(HERE, f), app)
    with open(os.path.join(app, 'גלריית פנים.cmd'), 'w', encoding='utf-8', newline='\r\n') as fh:
        fh.write(LAUNCHER)

    target = os.path.join(out, 'FaceGallery-portable.zip')
    with zipfile.ZipFile(target, 'w', zipfile.ZIP_DEFLATED) as z:
        for folder, _, files in os.walk(app):
            for f in files:
                p = os.path.join(folder, f)
                z.write(p, os.path.relpath(p, out))
    print(target, os.path.getsize(target) >> 20, 'MB')


if __name__ == '__main__':
    build(os.path.abspath(sys.argv[1]))

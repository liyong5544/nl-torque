"""Build an NSIS installer from an existing self-contained Windows publish directory."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("payload", type=Path)
parser.add_argument("output", type=Path)
args = parser.parse_args()
payload = args.payload.resolve()
output = args.output.resolve()
required = [
    "NL Torque V4.exe", "Launch-Device.ps1", "Nl.Torque.Backend.exe",
    "coreclr.dll", "web/index.html", "configuration/default_eni.xml",
    "platforms/windows/native/nl_acquisition.dll",
    "platforms/windows/native/pci_zecm.dll",
    "windows-window/Nl.Torque.Window.exe", "windows-window/coreclr.dll",
    "windows-window/WebView2Loader.dll",
    "windows-reports/Nl.Torque.WindowsReports.exe", "windows-reports/coreclr.dll",
]
for name in required:
    if not (payload / name).is_file():
        raise SystemExit(f"Missing publish file: {name}")
for name in ["Nl.Torque.Backend.runtimeconfig.json",
             "windows-window/Nl.Torque.Window.runtimeconfig.json",
             "windows-reports/Nl.Torque.WindowsReports.runtimeconfig.json"]:
    runtime = json.loads((payload / name).read_text())["runtimeOptions"]
    if not runtime.get("includedFrameworks"):
        raise SystemExit(f"Not a self-contained publish: {name}")
# Reject a publish containing stale frontend files, even when file timestamps differ.
web_source = Path(__file__).resolve().parents[3] / "web"
for source in web_source.iterdir():
    if source.suffix in {".js", ".css"} or source.name in {"index.html", "company-logo.ico"}:
        target = payload / "web" / source.name
        if not target.is_file() or target.read_bytes() != source.read_bytes():
            raise SystemExit(f"Stale publish frontend: {source.name}; publish again before packaging")
output.parent.mkdir(parents=True, exist_ok=True)
if output.exists():
    raise SystemExit(f"Output already exists: {output}")
files = sorted(p for p in payload.rglob("*") if p.is_file() and p.name != ".DS_Store")
manifest = {p.relative_to(payload).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
            for p in files}
(payload / "manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
files.append(payload / "manifest.json")
with tempfile.TemporaryDirectory(prefix="nl-torque-installer-") as temp:
    removal = Path(temp) / "remove-files.nsh"
    lines = []
    for path in files:
        if path.relative_to(payload).parts[0].lower() == "data":
            continue  # User data and seeded images survive uninstall.
        name = str(path.relative_to(payload)).replace("/", "\\")
        if any(c in name for c in ['"', '$']):
            raise SystemExit(f"Unsupported installer path: {name}")
        lines.append(f'Delete "$INSTDIR\\{name}"')
    directories = {p.parent for p in files}
    for directory in list(directories):
        directories.update(p for p in directory.parents if p != payload and payload in p.parents)
    for directory in sorted(directories, key=lambda p: len(p.parts), reverse=True):
        if directory != payload and directory.relative_to(payload).parts[0].lower() != "data":
            name = str(directory.relative_to(payload)).replace("/", "\\")
            lines.append(f'RMDir "$INSTDIR\\{name}"')
    removal.write_text("\n".join(lines), encoding="utf-8")
    subprocess.run(["makensis", f"-DPAYLOAD={payload}", f"-DOUTPUT={output}",
                    f"-DREMOVE_FILES={removal}", str(Path(__file__).with_name("installer.nsi").resolve())], check=True)
digest = hashlib.sha256(output.read_bytes()).hexdigest()
output.with_suffix(output.suffix + ".sha256").write_text(f"{digest}  {output.name}\n")
print(f"Installer ready: {output} ({output.stat().st_size / 1_000_000:.1f} MB)")

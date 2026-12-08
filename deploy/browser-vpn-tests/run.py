"""Build and exercise isolated browser configuration without touching a running VPN."""
import pathlib, subprocess, tempfile, sys
from xml.sax.saxutils import escape

repo = pathlib.Path(__file__).resolve().parents[2]
build = (pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else repo / "out/browser-vpn-build").resolve()
with tempfile.TemporaryDirectory(prefix="vless-browser-test-") as folder:
    root = pathlib.Path(folder)
    (root / "Program.cs").write_text((pathlib.Path(__file__).parent / "Program.cs.txt").read_text(encoding="utf-8"), encoding="utf-8")
    (root / "Test.csproj").write_text('''<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0-windows</TargetFramework>
<UseWPF>true</UseWPF><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
<ItemGroup>''' + ''.join(f'<Reference Include="{name}"><HintPath>{escape(str(build / (name + ".dll")))}</HintPath></Reference>' for name in ["VlessVPN", "Newtonsoft.Json"]) + '</ItemGroup></Project>', encoding="utf-8")
    fixtures = root / "languages"
    subprocess.run(["dotnet", "run", "--project", str(root / "Test.csproj"), "--", str(build / "xray-core/xray.exe"), str(fixtures)], check=True, timeout=120)
    subprocess.run([str(build / "xray-core/xray.exe"), "run", "-test", "-config", str(fixtures / "xhttp-rotation.json")], check=True, timeout=15)
    from browser_languages import verify_browser_languages
    verify_browser_languages(fixtures)

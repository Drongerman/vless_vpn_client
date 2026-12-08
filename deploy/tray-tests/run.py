"""Exercise tray behavior on invisible test windows, never start the VPN app."""
import pathlib
import subprocess
import tempfile
import sys
from xml.sax.saxutils import escape

repo = pathlib.Path(__file__).resolve().parents[2]
build = (pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else repo / 'out/tray-mtproxy').resolve()
source = r'''
using System;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VlessVPN.Services;
class Program {
 static int checks;
 static void Check(bool value,string label) { if(!value)throw new Exception(label);Console.WriteLine("PASS "+label);checks++; }
 static void Pump() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background,new Action(()=>{}));
 static Window Window() => new Window {Title="VlessVPN isolated tray test",Width=160,Height=90,Opacity=0,ShowActivated=false,ShowInTaskbar=false,Icon=BitmapFrame.Create(new Uri("pack://application:,,,/VlessVPN;component/Assets/VlessVPN-icon.ico"))};
 [STAThread] static void Main() {
  var app=new Application {ShutdownMode=ShutdownMode.OnExplicitShutdown};
  var w=Window();bool closed=false;w.Closed+=(_,_)=>closed=true;
  using(var tray=new TrayWindowController(w,()=>true,()=>false)) {
   w.Show();Pump();w.WindowState=WindowState.Minimized;Pump();
   Check(!w.IsVisible&&!closed,"minimize hides without closing");
   tray.Restore();Pump();Check(w.IsVisible&&w.WindowState==WindowState.Normal,"restore returns normal window");
   w.Close();Pump();Check(!closed&&!w.IsVisible,"close button hides without exiting");
   tray.Restore();Pump();Check(w.IsVisible,"restore after close");
   tray.Exit();Pump();Check(closed,"explicit tray exit closes window");
  }
  var disabled=Window();bool disabledClosed=false;disabled.Closed+=(_,_)=>disabledClosed=true;
  using(var tray=new TrayWindowController(disabled,()=>false,()=>false)) {
   disabled.Show();disabled.WindowState=WindowState.Minimized;Pump();
   Check(disabled.IsVisible,"disabled tray setting preserves normal minimize");
   disabled.Close();Pump();Check(disabledClosed,"disabled setting allows normal close");
  }
  var ending=Window();bool endingClosed=false;ending.Closed+=(_,_)=>endingClosed=true;
  using(var tray=new TrayWindowController(ending,()=>true,()=>true)) {
   ending.Show();ending.Close();Pump();Check(endingClosed,"Windows session shutdown is not cancelled");
  }
  Console.WriteLine(checks+" tray checks passed; no VPN service created.");
  app.Shutdown();
 }
}
'''
with tempfile.TemporaryDirectory(prefix='vless-tray-test-') as folder:
    root = pathlib.Path(folder)
    (root / 'Program.cs').write_text(source, encoding='utf-8')
    refs = ''.join(f'<Reference Include="{name}"><HintPath>{escape(str(build / (name + ".dll")))}</HintPath></Reference>'
                   for name in ['VlessVPN', 'Hardcodet.NotifyIcon.Wpf'])
    (root / 'Test.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
        '<TargetFramework>net8.0-windows</TargetFramework><UseWPF>true</UseWPF></PropertyGroup><ItemGroup>'
        + refs + '</ItemGroup></Project>', encoding='utf-8')
    subprocess.run(['dotnet', 'run', '--project', str(root / 'Test.csproj')], check=True, timeout=100)

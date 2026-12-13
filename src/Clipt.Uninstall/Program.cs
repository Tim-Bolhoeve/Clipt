// Uninstall.exe — sits next to Clipt.exe in the install folder so people can remove Clipt without hunting
// through Windows settings. Same flow as the button under Settings → Over Clipt.
using System.Runtime.InteropServices;
using Clipt.Core;

const uint MB_YESNO = 0x4, MB_ICONQUESTION = 0x20, MB_ICONINFORMATION = 0x40, IDYES = 6;

Velopack.VelopackApp.Build().Run(); // needed in every exe of the package, or Velopack does not see the install
Log.Init(Settings.AppDataFolder, "uninstall.log");
Lang.Apply(Settings.LoadOrCreate(Settings.DefaultPath).Language);
if (!AppUpdate.IsInstalled)
{
    MessageBoxW(IntPtr.Zero, T("This is not an installed copy of Clipt, so there is nothing to uninstall.", "Dit is geen geïnstalleerde Clipt, dus er valt niets te verwijderen."), "Clipt", MB_ICONINFORMATION);
    return 1;
}
if (MessageBoxW(IntPtr.Zero, AppUpdate.UninstallQuestion, T("Uninstall Clipt", "Clipt verwijderen"), MB_YESNO | MB_ICONQUESTION) != IDYES) return 0;
return AppUpdate.StartUninstall() ? 0 : 1;

[DllImport("user32.dll", CharSet = CharSet.Unicode)]
static extern uint MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

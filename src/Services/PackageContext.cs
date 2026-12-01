using System.Runtime.InteropServices;
using System.Text;

namespace TaskDock.Services;

/// <summary>
/// Erkennt, ob TaskDock im Paket-Kontext einer Store-App läuft (z. B. aus deren Terminal gestartet).
/// Dann leitet Windows Schreibzugriffe auf %APPDATA% und Teile der Registry in den privaten Ordner dieser App um.
/// </summary>
internal static class PackageContext
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int length, StringBuilder? name);

    private const int APPMODEL_ERROR_NO_PACKAGE = 15700;

    public static bool IsInsideOtherApp()
    {
        try
        {
            int length = 0;
            return GetCurrentPackageFullName(ref length, null) != APPMODEL_ERROR_NO_PACKAGE;
        }
        catch { return false; } // ältere Windows-Versionen ohne diese Funktion
    }
}

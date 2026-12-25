using System.Windows;
using System.Runtime.InteropServices;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
namespace Specula.Setup;
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if(args.Length!=0 && args is not ["--remove"]) return 2;
        try
        {
            var app = new Application();
            return app.Run(new SetupWindow(new Engine(),args.Length==1));
        }
        catch(Exception)
        {
            MessageBox.Show(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName=="ru" ?
                "Не удалось открыть установщик. Проверьте файл и совместимость Windows." :
                "Setup could not open. Check the package and Windows compatibility.",
                "SPECULA Setup",MessageBoxButton.OK,MessageBoxImage.Error);
            return 1;
        }
    }
}

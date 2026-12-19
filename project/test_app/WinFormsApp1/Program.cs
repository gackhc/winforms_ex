using WinFormsApp1.Features.Main;
using WinFormsApp1.Logging;
using Serilog;

namespace WinFormsApp1
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            Serilog.Debugging.SelfLog.Enable(message => System.Diagnostics.Trace.WriteLine(message));
            Log.Logger = AppLog.Create(AppLog.DirectoryPath);
            var system = AppLog.Tag("SYSTEM");
            try
            {
                 system.Information("프로그램 시작");
                using var form = new MainForm();
                form.InitializeMonitor();
                Application.Run(form);
            }
            catch (Exception ex)
            {
                system.Fatal(ex, "프로그램 오류");
                throw;
            }
            finally
            {
                system.Information("프로그램 종료");
                Log.CloseAndFlush();
            }
        }
    }
}

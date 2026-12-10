namespace Consysto.Nesting.Desktop;
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        try
        {
            AppLoc.Apply(UiSettings.Load().Language);
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
        }
        catch(Exception ex)
        {
            var message=ex.ToString();
            try
            {
                var folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Consysto","Nesting");
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder,"startup-errors.log"),$"{DateTimeOffset.Now:O}\r\n{message}\r\n\r\n");
            }
            catch { /* Logging must not hide the original failure. */ }
            MessageBox.Show(
                AppLoc.T(
                    "Ошибка запуска Consysto Nesting:\n"+ex.Message+"\n\nПодробности: %LOCALAPPDATA%\\Consysto\\Nesting\\startup-errors.log",
                    "Failed to start Consysto Nesting:\n"+ex.Message+"\n\nDetails: %LOCALAPPDATA%\\Consysto\\Nesting\\startup-errors.log"),
                "Consysto Nesting",MessageBoxButtons.OK,MessageBoxIcon.Error);
        }
    }
}

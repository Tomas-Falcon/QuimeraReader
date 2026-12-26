namespace QuimeraReader.Desktop.Services;

/// <summary>
/// En Wayland el icono de la ventana sale de un archivo .desktop con el nombre de la app; sin él, el escritorio pone el
/// suyo genérico (una "W"). Quien abre la app sin pasar por install.sh recibe uno oculto: da el icono, no toca el menú.
/// </summary>
public static class LinuxWindowIcon
{
    private const string FileName = "QuimeraReader.Desktop.desktop";
    private const string Mark = "X-QuimeraReader-Auto=true";

    public static void Register(string appDirectory)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrEmpty(data))
                data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            Write(Path.Combine(data, "applications"), appDirectory.TrimEnd('/'));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[Icon] {ex.Message}");
        }
    }

    private static void Write(string applications, string appDirectory)
    {
        var file = Path.Combine(applications, FileName);
        var current = File.Exists(file) ? File.ReadAllText(file) : null;
        // El de install.sh (o uno propio del usuario) manda; el nuestro se rehace si la carpeta de la app cambió
        if (current != null && !current.Contains(Mark)) return;

        var entry = $"""
            [Desktop Entry]
            Type=Application
            Name=QuimeraReader
            Exec="{appDirectory}/QuimeraReader.Desktop"
            Path={appDirectory}
            Icon={appDirectory}/wwwroot/favicon.png
            Terminal=false
            NoDisplay=true
            StartupWMClass=QuimeraReader.Desktop
            {Mark}

            """.ReplaceLineEndings("\n");
        if (current == entry) return;
        Directory.CreateDirectory(applications);
        File.WriteAllText(file, entry);
    }
}

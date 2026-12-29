using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;

namespace QuimeraReader.Shared.Services;

/// <summary>
/// Actualización de las apps de escritorio, que son una carpeta suelta. Un programa abierto no puede sustituirse a sí
/// mismo: la versión nueva se descomprime aparte, se arranca con <see cref="Argument"/>, espera a que se cierre la
/// vieja, copia sus archivos encima y abre la app ya actualizada.
/// </summary>
public static class FolderUpdate
{
    public const string Argument = "--apply-update";
    private const string BackupName = ".quimera-update-backup";

    /// <summary>Solo sirve en una carpeta en la que se pueda escribir (no en Archivos de programa o /opt).</summary>
    public static bool CanWrite(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, ".quimera-update-test");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void Extract(string package, string destination)
    {
        if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
        Directory.CreateDirectory(destination);
        if (package.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(package, destination);
            return;
        }
        // El tar conserva el permiso de ejecución
        using var gzip = new GZipStream(File.OpenRead(package), CompressionMode.Decompress);
        TarFile.ExtractToDirectory(gzip, destination, overwriteFiles: false);
    }

    /// <summary>Arranca la versión nueva para que sustituya a la de <paramref name="target"/> cuando este proceso termine.</summary>
    public static bool Launch(string stagedExecutable, string target)
    {
        var start = new ProcessStartInfo(stagedExecutable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(stagedExecutable)! };
        start.ArgumentList.Add(Argument);
        start.ArgumentList.Add(Path.TrimEndingDirectorySeparator(target));
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var process = Process.Start(start);
        return process != null;
    }

    /// <summary>Al principio del programa: si se arrancó para actualizar, lo hace y devuelve true (hay que salir).</summary>
    public static bool RunIfRequested(string[] args)
    {
        var index = Array.IndexOf(args, Argument);
        if (index < 0) return false;
        if (args.Length < index + 3 || !int.TryParse(args[index + 2], out var oldProcess)) return true;

        var target = args[index + 1];
        var executable = Path.Combine(target, Path.GetFileName(Environment.ProcessPath!));
        // Solo sobre una carpeta que ya tiene la app
        if (!File.Exists(executable)) return true;
        if (!WaitForExit(oldProcess)) return true;

        Apply(AppContext.BaseDirectory, target);
        // También si falló: se abre la versión de antes, que quedó como estaba
        using var _ = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = target });
        return true;
    }

    private static bool WaitForExit(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (ArgumentException)
        {
            return true; // ya no existe
        }
    }

    /// <summary>
    /// Copia los archivos de la versión nueva sobre la instalada y no toca los demás: la app pudo descomprimirse en una
    /// carpeta con cosas del usuario. Si algo falla, deja todo como estaba y devuelve false.
    /// </summary>
    public static bool Apply(string source, string target)
    {
        var backup = Path.Combine(target, BackupName);
        var replaced = new List<string>();
        var added = new List<string>();
        try
        {
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList())
            {
                var relative = Path.GetRelativePath(source, file);
                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination))
                {
                    var saved = Path.Combine(backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    Retry(() => File.Move(destination, saved));
                    replaced.Add(relative);
                }
                else added.Add(relative);
                File.Copy(file, destination);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"[Update] {ex.Message}");
            foreach (var relative in added) TryDo(() => File.Delete(Path.Combine(target, relative)));
            foreach (var relative in replaced)
                TryDo(() => File.Move(Path.Combine(backup, relative), Path.Combine(target, relative), overwrite: true));
            TryDo(() => Directory.Delete(backup, recursive: true));
            return false;
        }
        TryDo(() => Directory.Delete(backup, recursive: true));
        return true;
    }

    // Windows suelta los archivos un poco después de cerrarse el programa
    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20) { Thread.Sleep(250); }
        }
    }

    private static void TryDo(Action action)
    {
        try { action(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ClientLog.Swallowed(ex, "Limpiar tras la actualización"); }
    }
}

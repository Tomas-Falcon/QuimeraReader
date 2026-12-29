using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace QuimeraReader.Application.Common;

public static class FolderAccess
{
    public static string Explain(string folder) =>
        $"No se puede acceder a la carpeta \"{folder}\". Comprueba que existe, que el disco está conectado y que el servidor tiene permiso para leerla.";

    public static bool CanRead(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return false;
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            entries.MoveNext();
            return true;
        }
        catch (Exception ex) when (IsAccessError(ex)) { return false; }
    }

    /// <summary>Un disco sin montar deja muchas veces su carpeta vacía, no la quita.</summary>
    public static bool IsMissingOrEmpty(string folder)
    {
        try { return !Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch (Exception ex) when (IsAccessError(ex)) { return true; }
    }

    /// <summary>
    /// Archivos de la carpeta y sus subcarpetas. Una subcarpeta ilegible no impide leer las demás: queda en
    /// <paramref name="unavailable"/>.
    /// </summary>
    public static List<string> ListFiles(string root, ICollection<string> unavailable, Func<string, (string[] Files, string[] Folders)>? read = null)
    {
        read ??= folder => (Directory.GetFiles(folder), Directory.GetDirectories(folder));
        var files = new List<string>();
        var folders = new Stack<string>([root]);
        while (folders.TryPop(out var folder))
        {
            try
            {
                var content = read(folder);
                files.AddRange(content.Files);
                foreach (var child in content.Folders) folders.Push(child);
            }
            catch (Exception ex) when (IsAccessError(ex)) { unavailable.Add(folder); }
        }
        return files;
    }

    public static bool IsAccessError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}

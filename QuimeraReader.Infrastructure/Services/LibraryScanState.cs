namespace QuimeraReader.Infrastructure.Services;

public class LibraryScanState
{
    private readonly SemaphoreSlim _wake = new(0, 1);
    private int _requested;
    private int _cancelled;

    public bool IsScanning { get; set; }
    public int TotalFilesFound { get; set; }
    public int FilesProcessed { get; set; }
    public string CurrentFile { get; set; } = string.Empty;

    /// <summary>Carpetas de entrada que no se pudieron leer en el último escaneo.</summary>
    public IReadOnlyList<string> UnavailableFolders { get; set; } = [];

    /// <summary>Mientras está a true el escáner no empieza ni continúa (p. ej. durante el vaciado de la biblioteca).</summary>
    public volatile bool Paused;

    /// <summary>Escaneo pedido a mano: despierta al escáner en vez de esperar a su próxima vuelta.</summary>
    public void RequestScan()
    {
        Interlocked.Exchange(ref _cancelled, 0);
        Interlocked.Exchange(ref _requested, 1);
        IsScanning = true;
        try { _wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Para el escaneo en curso; los archivos que faltaban no se importan hasta que se pida otro.</summary>
    public void CancelScan()
    {
        Interlocked.Exchange(ref _cancelled, 1);
        IsScanning = false;
    }

    public bool CancelRequested => Volatile.Read(ref _cancelled) == 1;

    /// <summary>true si esta vuelta se pidió a mano.</summary>
    public bool TakeRequest() => Interlocked.Exchange(ref _requested, 0) == 1;
    public void ClearCancel() => Interlocked.Exchange(ref _cancelled, 0);

    public Task WaitForRequestAsync(TimeSpan limit, CancellationToken cancellationToken) => _wake.WaitAsync(limit, cancellationToken);
}

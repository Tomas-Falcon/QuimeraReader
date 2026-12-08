using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Application.Common;

/// <summary>Resumen de la lectura de un usuario: velocidad, minutos de hoy y racha de días.</summary>
public sealed record ReadingStatsResult(int? WordsPerMinute, int SampleMinutes, int MinutesToday, int StreakDays, DateTime? LastReadAt);

public static class ReadingStats
{
    /// <summary>Por debajo de esto no hay datos suficientes para dar una velocidad propia.</summary>
    public const int MinSampleSeconds = 180;
    /// <summary>Se usan las sesiones más recientes: la velocidad cambia con el tiempo y con el tipo de libro.</summary>
    public const int RecentSessions = 30;
    /// <summary>Velocidades fuera de este rango son errores de medida (páginas pasadas sin leer, pantalla olvidada).</summary>
    public const int MinWpm = 60, MaxWpm = 900;
    /// <summary>Minutos que tiene que leer en un día para que cuente en la racha.</summary>
    public const int StreakMinSeconds = 60;

    /// <param name="sessions">Sesiones del usuario (cualquier orden).</param>
    /// <param name="nowUtc">Ahora, en UTC.</param>
    /// <param name="utcOffsetMinutes">Desfase horario del usuario, para saber qué es "hoy" para él.</param>
    public static ReadingStatsResult Compute(IEnumerable<ReadingSession> sessions, DateTime nowUtc, int utcOffsetMinutes)
    {
        var list = sessions.OrderByDescending(s => s.EndedAt).ToList();
        var offset = TimeSpan.FromMinutes(utcOffsetMinutes);

        var recent = list.Where(s => s.ActiveSeconds > 0 && s.WordsRead > 0).Take(RecentSessions).ToList();
        var seconds = recent.Sum(s => (long)s.ActiveSeconds);
        var words = recent.Sum(s => (long)s.WordsRead);
        int? wpm = null;
        if (seconds >= MinSampleSeconds)
        {
            var value = (int)Math.Round(words / (seconds / 60.0));
            if (value is >= MinWpm and <= MaxWpm) wpm = value;
        }

        DateOnly LocalDay(DateTime utc) => DateOnly.FromDateTime(utc + offset);
        var today = LocalDay(nowUtc);
        var secondsByDay = list.GroupBy(s => LocalDay(s.EndedAt)).ToDictionary(g => g.Key, g => g.Sum(s => s.ActiveSeconds));
        var minutesToday = secondsByDay.TryGetValue(today, out var t) ? t / 60 : 0;

        // Racha: días seguidos con lectura. Si hoy todavía no leyó, la racha de ayer sigue viva.
        var streak = 0;
        var day = secondsByDay.GetValueOrDefault(today) >= StreakMinSeconds ? today : today.AddDays(-1);
        while (secondsByDay.GetValueOrDefault(day) >= StreakMinSeconds)
        {
            streak++;
            day = day.AddDays(-1);
        }

        return new ReadingStatsResult(wpm, (int)(seconds / 60), minutesToday, streak, list.FirstOrDefault()?.EndedAt);
    }
}

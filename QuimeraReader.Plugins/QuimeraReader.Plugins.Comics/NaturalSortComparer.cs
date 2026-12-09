namespace QuimeraReader.Plugins.Comics;

/// <summary>
/// Orden "natural" de nombres de página: "p2.jpg" antes que "p10.jpg". Compara por tramos: los numéricos por valor y
/// el resto sin distinguir mayúsculas. Las carpetas cuentan ("cap1/01.jpg" antes que "cap2/01.jpg").
/// </summary>
public sealed class NaturalSortComparer : IComparer<string>
{
    public static readonly NaturalSortComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsAsciiDigit(x[i]) && char.IsAsciiDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                while (j < y.Length && char.IsAsciiDigit(y[j])) j++;
                var a = x.AsSpan(si, i - si).TrimStart('0');
                var b = y.AsSpan(sj, j - sj).TrimStart('0');
                if (a.Length != b.Length) return a.Length.CompareTo(b.Length);
                var cmp = a.SequenceCompareTo(b);
                if (cmp != 0) return cmp;
                // "01" y "1" valen lo mismo: el de más ceros va después, para que el orden sea estable
                var zeros = (i - si).CompareTo(j - sj);
                if (zeros != 0) return zeros;
                continue;
            }

            var cx = char.ToLowerInvariant(x[i]);
            var cy = char.ToLowerInvariant(y[j]);
            // El separador de carpeta va antes que cualquier otro carácter: "a/b" antes que "a b"
            if (cx != cy)
            {
                if (cx == '/') return -1;
                if (cy == '/') return 1;
                return cx.CompareTo(cy);
            }
            i++;
            j++;
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}

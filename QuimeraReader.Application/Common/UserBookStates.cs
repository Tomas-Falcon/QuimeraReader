using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using QuimeraReader.Application.Interfaces;
using QuimeraReader.Domain.Entities;

namespace QuimeraReader.Application.Common;

/// <summary>Acceso al estado de lectura de un usuario sobre un libro (la fila se crea la primera vez que hace falta).</summary>
public static class UserBookStates
{
    public static async Task<UserBookState> GetOrAddAsync(IAppDbContext db, int userId, int bookId, CancellationToken cancellationToken = default)
    {
        var state = db.UserBookStates.Local.FirstOrDefault(s => s.UserId == userId && s.BookId == bookId)
                    ?? await db.UserBookStates.FirstOrDefaultAsync(s => s.UserId == userId && s.BookId == bookId, cancellationToken);
        if (state != null) return state;

        state = new UserBookState { UserId = userId, BookId = bookId };
        db.UserBookStates.Add(state);
        return state;
    }

    /// <summary>
    /// Cambia el estado de lectura. Pasar a "Leyendo", "Siguiente" o "Leído" cuenta como actividad (LastReadAt),
    /// así aparece arriba en las listas ordenadas por lectura reciente.
    /// </summary>
    public static void SetStatus(UserBookState state, string? status, DateTime nowUtc)
    {
        if (state.ReadingStatus != status && (status == "Reading" || status == "NextToRead" || status == "Read"))
        {
            state.LastReadAt = nowUtc;
        }
        state.ReadingStatus = status;
    }
}

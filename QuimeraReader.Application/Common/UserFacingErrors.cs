using System;
using System.IO;

namespace QuimeraReader.Application.Common;

/// <summary>El mensaje de esta excepción está escrito para el usuario y se le puede enseñar; el de las demás solo va al registro.</summary>
public interface IUserFacingError
{
    public const string Generic = "Algo falló en el servidor. El detalle está en su registro.";

    public static string MessageFor(Exception ex) => ex is IUserFacingError ? ex.Message : Generic;
}

public sealed class InvalidBackupException(string message) : Exception(message), IUserFacingError;

public sealed class LibraryResetBlockedException(string message) : InvalidOperationException(message), IUserFacingError;

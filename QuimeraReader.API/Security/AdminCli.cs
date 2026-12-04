using Microsoft.AspNetCore.Identity;
using QuimeraReader.Infrastructure.Identity;

namespace QuimeraReader.API.Security;

/// <summary>
/// Recuperación desde la consola del servidor, sin web:
/// <c>dotnet QuimeraReader.API.dll admin reset-password &lt;usuario&gt;</c>
/// (en Docker: <c>docker exec quimerareader dotnet QuimeraReader.API.dll admin reset-password &lt;usuario&gt;</c>).
/// Imprime una contraseña temporal, obliga a cambiarla al entrar, desbloquea la cuenta y cierra sus sesiones.
/// </summary>
public static class AdminCli
{
    public static bool IsCliInvocation(string[] args) =>
        args.Length >= 1 && string.Equals(args[0], "admin", StringComparison.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        if (args.Length != 3 || !string.Equals(args[1], "reset-password", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Uso: dotnet QuimeraReader.API.dll admin reset-password <usuario>");
            return 2;
        }

        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();

        var user = await users.FindByNameAsync(args[2]);
        if (user == null)
        {
            Console.Error.WriteLine($"No existe el usuario '{args[2]}'.");
            return 1;
        }

        var password = UserBootstrapper.GenerateTemporaryPassword();
        var reset = await UserBootstrapper.ReplacePasswordAsync(users, user, password);
        if (!reset.Succeeded)
        {
            Console.Error.WriteLine("No se pudo cambiar la contraseña: " + string.Join(" ", reset.Errors.Select(e => e.Description)));
            return 1;
        }

        user.MustChangePassword = true;
        user.IsDisabled = false;
        await users.UpdateAsync(user);
        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        await sessions.RevokeAllAsync(user.Id);

        Console.WriteLine($"Contraseña temporal de '{user.UserName}': {password}");
        Console.WriteLine("Se pedirá cambiarla al entrar. Todas sus sesiones se han cerrado.");
        return 0;
    }
}

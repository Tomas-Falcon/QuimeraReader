// PendingReadingSender solo mira quién es el usuario; el AuthStateService de verdad arrastra media aplicación cliente.
namespace QuimeraReader.Shared.Services;

public sealed class CurrentUser
{
    public int Id { get; set; }
}

public sealed class AuthStateService
{
    public CurrentUser? User { get; set; }
}

using Android.OS;
using AndroidX.Core.View;
using Color = Android.Graphics.Color;

namespace QuimeraReader.Mobile.Platforms.Android;

/// <summary>Barras de estado y de navegación de Android acordes al tema de la página</summary>
public static class SystemChrome
{
    private static bool _immersive;

    public static void Apply(string topColor, bool topIsLight, string bottomColor, bool bottomIsLight, bool immersive)
    {
        var activity = Platform.CurrentActivity;
        var window = activity?.Window;
        if (window == null) return;

        Color top, bottom;
        try
        {
            top = Color.ParseColor(topColor);
            bottom = Color.ParseColor(bottomColor);
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            return;
        }

        // Desde Android 15 la app dibuja de borde a borde y SetStatusBarColor no hace nada: lo que se ve detrás de las
        // barras es el fondo de la página nativa, así que se pinta ese fondo. En versiones anteriores, además, el color.
        MainPage.SetChromeBackground(Microsoft.Maui.Graphics.Color.FromArgb(topColor), Microsoft.Maui.Graphics.Color.FromArgb(bottomColor));
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
#pragma warning disable CA1422 // obsoleto en API 35+, pero es lo que funciona antes
            window.SetStatusBarColor(top);
            window.SetNavigationBarColor(bottom);
#pragma warning restore CA1422
        }

        var controller = WindowCompat.GetInsetsController(window, window.DecorView);
        if (controller == null) return;
        // "Light" = fondo claro, iconos oscuros
        controller.AppearanceLightStatusBars = topIsLight;
        controller.AppearanceLightNavigationBars = bottomIsLight;

        if (immersive != _immersive)
        {
            _immersive = immersive;
            if (immersive)
            {
                controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;
                controller.Hide(WindowInsetsCompat.Type.SystemBars());
            }
            else
            {
                controller.Show(WindowInsetsCompat.Type.SystemBars());
            }
        }
    }
}

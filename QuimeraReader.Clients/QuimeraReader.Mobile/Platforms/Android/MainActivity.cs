using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;

namespace QuimeraReader.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        // La tecla Atrás (botón de la barra de 3 botones, teclado) llega antes al WebView, que con el foco hace su propio
        // GoBack() (saltándose entradas de pushState) y luego además salta el Atrás de la página: se le quita al WebView y
        // se manda por el mismo camino que el gesto de volver (MainPage.OnBackButtonPressed).
        if (e?.KeyCode == Keycode.Back)
        {
            if (e.Action == KeyEventActions.Up && !e.IsCanceled) OnBackPressedDispatcher.OnBackPressed();
            return true;
        }
        return base.DispatchKeyEvent(e);
    }

    protected override void OnDestroy()
    {
        // Sin actividad no hay WebView ni <audio>: fuera la notificación de reproducción
        if (IsFinishing) QuimeraReader.Mobile.Platforms.Android.AudioPlaybackService.StopPlayback();
        base.OnDestroy();
    }
}

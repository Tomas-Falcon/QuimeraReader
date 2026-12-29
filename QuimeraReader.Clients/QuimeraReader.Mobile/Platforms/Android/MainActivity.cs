using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using QuimeraReader.Mobile.Platforms.Android;

namespace QuimeraReader.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTask, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
// Los gestores de archivos no se ponen de acuerdo en el tipo de los cómics: muchos mandan "application/octet-stream"
[IntentFilter([Intent.ActionSend, Intent.ActionSendMultiple], Categories = [Intent.CategoryDefault], Label = "QuimeraReader", DataMimeTypes =
[
    "application/epub+zip", "application/vnd.comicbook+zip", "application/vnd.comicbook-rar", "application/x-cbz", "application/x-cbr", "application/x-cb7",
    "application/octet-stream", "audio/mpeg", "audio/mp3", "audio/mp4", "audio/m4a", "audio/x-m4a", "audio/m4b", "audio/x-m4b", "audio/wav", "audio/x-wav", "audio/ogg", "application/ogg",
])]
// Abrir con: solo libros y cómics (no es un reproductor para cualquier audio del móvil)
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault], Label = "QuimeraReader", DataScheme = "content", DataMimeTypes =
[
    "application/epub+zip", "application/vnd.comicbook+zip", "application/vnd.comicbook-rar", "application/x-cbz", "application/x-cbr", "application/x-cb7",
])]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Al recrear la actividad o abrirla desde Recientes, Android vuelve a entregar el intent de la última vez
        if (savedInstanceState == null && Intent is { } intent && !intent.Flags.HasFlag(ActivityFlags.LaunchedFromHistory))
            SharedIntents.Receive(this, intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent != null) SharedIntents.Receive(this, intent);
    }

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

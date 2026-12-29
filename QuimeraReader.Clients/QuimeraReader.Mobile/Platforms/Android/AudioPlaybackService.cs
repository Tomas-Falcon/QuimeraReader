using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Media;
using Android.Media.Session;
using Android.OS;
using QuimeraReader.Mobile.Services;

namespace QuimeraReader.Mobile.Platforms.Android;

/// <summary>
/// Servicio en primer plano (tipo mediaPlayback) mientras suena el audiolibro: mantiene vivo el proceso con la pantalla
/// apagada y publica una MediaSession, con lo que aparecen los controles en la notificación y en la pantalla de bloqueo.
///
/// El audio real es el &lt;audio&gt; del WebView: la página informa del estado (HostBridge.OnMediaState) y los botones
/// devuelven comandos a la página (HostBridge.SendMediaCommand → qrHost.media.command).
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
public class AudioPlaybackService : Service
{
    private const string ChannelId = "qr_playback";
    private const int NotificationId = 4201;
    private const double SeekStepSeconds = 30;

    private const string ActionPlay = "quimerareader.action.PLAY";
    private const string ActionPause = "quimerareader.action.PAUSE";
    private const string ActionRewind = "quimerareader.action.REWIND";
    private const string ActionForward = "quimerareader.action.FORWARD";
    private const string CustomRewind = "rewind";
    private const string CustomForward = "forward";

    private static AudioPlaybackService? _instance;
    private static HostBridge.MediaState? _state;
    private static bool _askedNotificationPermission;

    private MediaSession? _session;
    private bool _foreground;

    /// <summary>Refleja el estado del &lt;audio&gt;: arranca el servicio al empezar a sonar</summary>
    public static void Update(HostBridge.MediaState state)
    {
        _state = state;
        if (_instance != null)
        {
            _instance.Refresh();
            return;
        }
        if (!state.Playing) return;

        var context = global::Android.App.Application.Context;
        RequestNotificationPermissionOnce();
        var intent = new Intent(context, typeof(AudioPlaybackService));
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) context.StartForegroundService(intent);
            else context.StartService(intent);
        }
        catch (Exception ex)
        {
            // Android 12+ no deja arrancarlo desde segundo plano; la próxima vez que suene en primer plano se reintenta
            global::Android.Util.Log.Warn("QRPlayback", $"No se pudo iniciar el servicio: {ex.Message}");
        }
    }

    /// <summary>Se cerró el lector: fuera notificación y servicio</summary>
    public static void StopPlayback()
    {
        _state = null;
        _instance?.StopEverything();
    }

    private static void RequestNotificationPermissionOnce()
    {
        // Las notificaciones de una MediaSession están exentas, pero sin permiso algunas versiones no las muestran
        if (_askedNotificationPermission || !OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        _askedNotificationPermission = true;
        var activity = Platform.CurrentActivity;
        if (activity == null) return;
        if (AndroidX.Core.Content.ContextCompat.CheckSelfPermission(activity, global::Android.Manifest.Permission.PostNotifications) == Permission.Granted) return;
        AndroidX.Core.App.ActivityCompat.RequestPermissions(activity, new[] { global::Android.Manifest.Permission.PostNotifications }, 4202);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        _instance = this;
        CreateChannel();

        _session = new MediaSession(this, "QuimeraReader");
        _session.SetCallback(new SessionCallback());
        var launch = PackageManager?.GetLaunchIntentForPackage(PackageName!);
        if (launch != null)
        {
            _session.SetSessionActivity(PendingIntent.GetActivity(this, 0, launch, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent));
        }
        _session.Active = true;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        switch (intent?.Action)
        {
            case ActionPlay: HostBridge.SendMediaCommand("play"); break;
            case ActionPause: HostBridge.SendMediaCommand("pause"); break;
            case ActionRewind: HostBridge.SendMediaCommand("seekBy", -SeekStepSeconds); break;
            case ActionForward: HostBridge.SendMediaCommand("seekBy", SeekStepSeconds); break;
        }
        // Siempre hay que pasar a primer plano tras StartForegroundService (aunque luego se pause)
        Refresh(forceForeground: !_foreground);
        return StartCommandResult.NotSticky;
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        // Al cerrar la app desde recientes el WebView desaparece: no tiene sentido dejar la notificación
        StopEverything();
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy()
    {
        if (_instance == this) _instance = null;
        _session?.Release();
        _session = null;
        base.OnDestroy();
    }

    private void Refresh(bool forceForeground = false)
    {
        var state = _state;
        if (state == null || _session == null)
        {
            if (forceForeground) StartAsForeground(BuildNotification(new HostBridge.MediaState { Title = "QuimeraReader" }));
            StopEverything();
            return;
        }

        UpdateSession(state);
        var notification = BuildNotification(state);
        if (state.Playing || forceForeground)
        {
            StartAsForeground(notification);
        }
        if (!state.Playing && _foreground)
        {
            // En pausa deja de ser primer plano pero la notificación se queda para poder reanudar
            if (OperatingSystem.IsAndroidVersionAtLeast(24)) StopForeground(StopForegroundFlags.Detach);
            _foreground = false;
        }
        if (!_foreground)
        {
            var manager = (NotificationManager?)GetSystemService(NotificationService);
            manager?.Notify(NotificationId, notification);
        }
    }

    private void StartAsForeground(Notification notification)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29)) StartForeground(NotificationId, notification, ForegroundService.TypeMediaPlayback);
        else StartForeground(NotificationId, notification);
        _foreground = true;
    }

    private void StopEverything()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(24)) StopForeground(StopForegroundFlags.Remove);
        _foreground = false;
        ((NotificationManager?)GetSystemService(NotificationService))?.Cancel(NotificationId);
        if (_session != null) _session.Active = false;
        StopSelf();
    }

    private void UpdateSession(HostBridge.MediaState state)
    {
        if (_session == null) return;
        var metadata = new MediaMetadata.Builder()
            .PutString(MediaMetadata.MetadataKeyTitle, state.Title ?? "QuimeraReader")!
            .PutString(MediaMetadata.MetadataKeyArtist, state.Subtitle ?? "")!
            .PutLong(MediaMetadata.MetadataKeyDuration, (long)(Math.Max(0, state.Duration) * 1000))!
            .Build();
        _session.SetMetadata(metadata);

        var actions = PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause |
                      PlaybackState.ActionSeekTo | PlaybackState.ActionFastForward | PlaybackState.ActionRewind;
        var playback = new PlaybackState.Builder()
            .SetActions(actions)!
            .SetState(state.Playing ? PlaybackStateCode.Playing : PlaybackStateCode.Paused,
                (long)(Math.Max(0, state.Position) * 1000), state.Playing ? (float)Math.Max(0.1, state.Rate) : 0f,
                SystemClock.ElapsedRealtime())!
            // En Android 13+ los botones de la notificación salen de la sesión: ±30 s como acciones propias
            .AddCustomAction(new PlaybackState.CustomAction.Builder(CustomRewind, "-30 s", global::Android.Resource.Drawable.IcMediaRew).Build())!
            .AddCustomAction(new PlaybackState.CustomAction.Builder(CustomForward, "+30 s", global::Android.Resource.Drawable.IcMediaFf).Build())!
            .Build();
        _session.SetPlaybackState(playback);
    }

    private Notification BuildNotification(HostBridge.MediaState state)
    {
        var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
#pragma warning disable CA1422
            : new Notification.Builder(this);
#pragma warning restore CA1422

        var launch = PackageManager?.GetLaunchIntentForPackage(PackageName!);
        if (launch != null)
        {
            builder.SetContentIntent(PendingIntent.GetActivity(this, 0, launch, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent));
        }

        builder.SetSmallIcon(state.Playing ? global::Android.Resource.Drawable.IcMediaPlay : global::Android.Resource.Drawable.IcMediaPause)
            .SetContentTitle(state.Title ?? "QuimeraReader")
            .SetContentText(state.Subtitle ?? "")
            .SetVisibility(NotificationVisibility.Public)
            .SetOnlyAlertOnce(true)
            .SetShowWhen(false)
            .SetOngoing(state.Playing)
            .AddAction(BuildAction(global::Android.Resource.Drawable.IcMediaRew, "-30 s", ActionRewind, 1))
            .AddAction(state.Playing
                ? BuildAction(global::Android.Resource.Drawable.IcMediaPause, GetString(Resource.String.playback_pause), ActionPause, 2)
                : BuildAction(global::Android.Resource.Drawable.IcMediaPlay, GetString(Resource.String.playback_play), ActionPlay, 3))
            .AddAction(BuildAction(global::Android.Resource.Drawable.IcMediaFf, "+30 s", ActionForward, 4));

        var style = new Notification.MediaStyle();
        style.SetShowActionsInCompactView(0, 1, 2);
        if (_session?.SessionToken is { } token) style.SetMediaSession(token);
        builder.SetStyle(style);
        return builder.Build()!;
    }

    private Notification.Action BuildAction(int icon, string title, string action, int requestCode)
    {
        var intent = new Intent(this, typeof(AudioPlaybackService)).SetAction(action);
        var pending = PendingIntent.GetService(this, requestCode, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
#pragma warning disable CA1422
        return new Notification.Action.Builder(Icon.CreateWithResource(this, icon), title, pending).Build()!;
#pragma warning restore CA1422
    }

    private void CreateChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var channel = new NotificationChannel(ChannelId, GetString(Resource.String.playback_channel), NotificationImportance.Low)
        {
            Description = GetString(Resource.String.playback_channel_description)
        };
        channel.SetShowBadge(false);
        ((NotificationManager?)GetSystemService(NotificationService))?.CreateNotificationChannel(channel);
    }

    /// <summary>Botones de la pantalla de bloqueo, auriculares y controles multimedia del sistema</summary>
    private sealed class SessionCallback : MediaSession.Callback
    {
        public override void OnPlay() => HostBridge.SendMediaCommand("play");
        public override void OnPause() => HostBridge.SendMediaCommand("pause");
        public override void OnFastForward() => HostBridge.SendMediaCommand("seekBy", SeekStepSeconds);
        public override void OnRewind() => HostBridge.SendMediaCommand("seekBy", -SeekStepSeconds);
        public override void OnSeekTo(long pos) => HostBridge.SendMediaCommand("seekTo", pos / 1000.0);

        public override void OnCustomAction(string action, Bundle? extras)
        {
            if (action == CustomRewind) HostBridge.SendMediaCommand("seekBy", -SeekStepSeconds);
            else if (action == CustomForward) HostBridge.SendMediaCommand("seekBy", SeekStepSeconds);
        }
    }
}

using QuimeraReader.Shared.Models;

namespace QuimeraReader.Shared.Components;

/// <summary>Los ajustes de transcripción que edita <c>WhisperSettings</c>. Los guarda el botón general de Ajustes.</summary>
public sealed class WhisperSettingsValues
{
    public const string Local = "LocalServer";
    public const string External = "ExternalApi";

    public string Mode { get; set; } = Local;
    public string LocalModelPath { get; set; } = "ggml-base.bin";
    public string Endpoint { get; set; } = "https://api.openai.com/v1/";
    /// <summary>El servidor devuelve una máscara si hay clave; reenviarla la conserva.</summary>
    public string ApiKey { get; set; } = string.Empty;
    // Sin valor por defecto: los modelos con tiempos de los servicios en la nube se retiran
    public string Model { get; set; } = string.Empty;

    public void Load(IReadOnlyDictionary<string, string> settings)
    {
        Mode = settings.GetValueOrDefault("WhisperMode", Mode);
        LocalModelPath = settings.GetValueOrDefault("WhisperModelPath", LocalModelPath);
        Endpoint = settings.GetValueOrDefault("OpenAIEndpoint", Endpoint);
        ApiKey = settings.GetValueOrDefault("OpenAIApiKey", ApiKey);
        Model = settings.GetValueOrDefault("OpenAITranscriptionModel", Model);
    }

    public IEnumerable<SystemSetting> ToSettings() =>
    [
        new() { Key = "WhisperMode", Value = Mode },
        new() { Key = "WhisperModelPath", Value = LocalModelPath?.Trim() ?? "" },
        new() { Key = "OpenAIEndpoint", Value = Endpoint?.Trim() ?? "" },
        new() { Key = "OpenAIApiKey", Value = ApiKey?.Trim() ?? "" },
        new() { Key = "OpenAITranscriptionModel", Value = Model?.Trim() ?? "" }
    ];
}

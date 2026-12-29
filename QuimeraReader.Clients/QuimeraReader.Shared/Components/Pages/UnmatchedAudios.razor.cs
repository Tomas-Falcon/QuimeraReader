using System.Net.Http.Json;
using Microsoft.AspNetCore.Components;
using QuimeraReader.Shared.Models;
using Radzen;

namespace QuimeraReader.Shared.Components.Pages;

public partial class UnmatchedAudios : QuimeraReader.Shared.Components.LocalizedComponentBase
{
    [Inject] public NavigationManager Navigation { get; set; } = default!;
    [Inject] public QuimeraReader.Shared.Services.AuthStateService Auth { get; set; } = default!;

    private bool _isLoading = false;
    private bool _isAutoMatching = false;

    // Valores de texto: con null en "Todos" el desplegable se veía vacío (RadzenDropDown trata null como "sin valor")
    private const string FilterAll = "all";
    private const string FilterMatched = "matched";
    private const string FilterUnmatched = "unmatched";
    private string _filter = FilterAll;

    public class FilterOption
    {
        public string Text { get; set; } = string.Empty;
        public string Value { get; set; } = FilterAll;
    }

    private List<FilterOption> _filterOptions = new();

    private List<ManagedAudioDto> _audios = new();
    private List<ManagedAudioDto> _filteredAudios = new();

    // Huérfanos: endpoint propio; asignados: por Id de pista (sin pasar por el lector ni guardar posición)
    private static string GetStreamPath(ManagedAudioDto audio) => audio.IsMatched
        ? $"api/media/audio-tracks/{audio.Id}"
        : $"api/books/unmatched-audios/{audio.Id}/stream";

    private string StatusText(ManagedAudioDto audio) => audio.IsMatched
        ? TranslationService["AudioManagement_StatusMatched"]
        : TranslationService["AudioManagement_StatusUnmatched"];

    /// <summary>"Pista 2 · 1:02:15" si se conocen; null si no hay nada que mostrar.</summary>
    private string? AudioMeta(ManagedAudioDto audio)
    {
        var parts = new List<string>();
        if (audio.IsMatched && audio.TrackNumber is int track) parts.Add(string.Format(TranslationService["Audio_TrackN"], track));
        if (audio.DurationSeconds is > 0) parts.Add(FormatDuration(audio.DurationSeconds.Value));
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string FormatDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    protected override async Task OnInitializedAsync()
    {
        // Página de administración: a un lector no se le carga nada (el servidor respondería 403)
        if (!Auth.IsAdmin) return;
        _filterOptions = new List<FilterOption>
        {
            new FilterOption { Text = TranslationService["AudioManagement_FilterAll"], Value = FilterAll },
            new FilterOption { Text = TranslationService["AudioManagement_FilterMatched"], Value = FilterMatched },
            new FilterOption { Text = TranslationService["AudioManagement_FilterUnmatched"], Value = FilterUnmatched }
        };
        await LoadAudios();
    }

    private bool _loadFailed;

    protected override Task OnConnectionChangedAsync() => _loadFailed && !IsOffline ? LoadAudios() : Task.CompletedTask;

    private async Task LoadAudios()
    {
        _isLoading = true;
        try
        {
            var result = await Http.GetFromJsonAsync<List<ManagedAudioDto>>("api/books/all-audios");
            _loadFailed = false;
            if (result != null)
            {
                _audios = result;
                ApplyFilter();
            }
        }
        catch (Exception ex)
        {
            _loadFailed = true;
            var reason = TranslationService.ReportError(ex);
            // Con audios ya en pantalla, un aviso; sin nada que enseñar, el estado de error con Reintentar
            if (_audios.Count > 0) ToastService.ShowError(string.Format(TranslationService["AudioManagement_ErrorLoad"], reason));
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void OnFilterChanged()
    {
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        _filteredAudios = _filter switch
        {
            FilterMatched => _audios.Where(a => a.IsMatched).ToList(),
            FilterUnmatched => _audios.Where(a => !a.IsMatched).ToList(),
            _ => _audios.ToList()
        };
    }

    private void NavigateToBook(int? bookId)
    {
        if (bookId.HasValue)
        {
            Navigation.NavigateTo($"/book/{bookId.Value}");
        }
    }

    private async Task AutoMatchAudios()
    {
        _isAutoMatching = true;
        try
        {
            var response = await Http.PostAsync("api/books/unmatched-audios/auto-match", null);
            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadAsStringAsync();
                ToastService.ShowSuccess(string.Format(TranslationService["AudioManagement_ProcessStarted"], result));
                await LoadAudios();
            }
            else
            {
                ToastService.ShowError(TranslationService["AudioManagement_ErrorAutoMatch"]);
            }
        }
        catch (Exception ex)
        {
            ToastService.ShowError(string.Format(TranslationService["Common_Error"], TranslationService.ReportError(ex)));
        }
        finally
        {
            _isAutoMatching = false;
        }
    }

    private ConfirmOptions YesNo => new() { OkButtonText = TranslationService["Common_Yes"], CancelButtonText = TranslationService["Common_No"] };

    private async Task DeleteAudio(ManagedAudioDto audio)
    {
        var confirm = await DialogService.Confirm(
            string.Format(TranslationService["AudioManagement_ConfirmDelete"], audio.FileName),
            TranslationService["AudioManagement_DeleteTitle"], YesNo);
        if (confirm == true)
        {
            try
            {
                var response = await Http.DeleteAsync($"api/books/unmatched-audios/{audio.Id}");
                if (response.IsSuccessStatusCode)
                {
                    ToastService.ShowSuccess(TranslationService["AudioManagement_Deleted"]);
                    await LoadAudios();
                }
                else
                {
                    ToastService.ShowError(TranslationService["AudioManagement_ErrorDelete"]);
                }
            }
            catch (Exception ex)
            {
                ToastService.ShowError(string.Format(TranslationService["Common_Error"], TranslationService.ReportError(ex)));
            }
        }
    }

    private async Task OpenMatchDialog(ManagedAudioDto audio)
    {
        var bookIdRes = await DialogService.OpenAsync<BookSelectionModal>(TranslationService["BookSelection_Title"], null, new Radzen.DialogOptions() { Width = "min(500px, 96vw)", Height = "600px" });
        if (bookIdRes is int bookId)
        {
            try
            {
                var response = await Http.PostAsync($"api/books/unmatched-audios/{audio.Id}/match/{bookId}", null);
                if (response.IsSuccessStatusCode)
                {
                    ToastService.ShowSuccess(TranslationService["AudioManagement_MatchedSuccess"]);
                    await LoadAudios();
                }
                else
                {
                    ToastService.ShowError(TranslationService["AudioManagement_ErrorMatch"]);
                }
            }
            catch (Exception ex)
            {
                ToastService.ShowError(string.Format(TranslationService["Common_Error"], TranslationService.ReportError(ex)));
            }
        }
    }

    private async Task OpenReassignDialog(ManagedAudioDto audio)
    {
        var bookIdRes = await DialogService.OpenAsync<BookSelectionModal>(TranslationService["Audio_ReassignTitle"], null, new Radzen.DialogOptions() { Width = "min(500px, 96vw)", Height = "600px" });
        if (bookIdRes is int targetBookId)
        {
            try
            {
                var response = await Http.PostAsync($"api/books/audio-tracks/{audio.Id}/reassign/{targetBookId}", null);
                if (response.IsSuccessStatusCode)
                {
                    ToastService.ShowSuccess(TranslationService["Audio_Reassigned"]);
                    await LoadAudios();
                }
                else
                {
                    ToastService.ShowError(TranslationService["Audio_ErrorReassign"]);
                }
            }
            catch (Exception ex)
            {
                ToastService.ShowError(string.Format(TranslationService["Common_Error"], TranslationService.ReportError(ex)));
            }
        }
    }

    private async Task UnmatchAudio(ManagedAudioDto audio)
    {
        var confirm = await DialogService.Confirm(
            string.Format(TranslationService["Audio_ConfirmUnlink"], audio.FileName),
            TranslationService["Audio_UnlinkTitle"], YesNo);
        if (confirm == true)
        {
            try
            {
                var response = await Http.PostAsync($"api/books/audio-tracks/{audio.Id}/unmatch", null);
                if (response.IsSuccessStatusCode)
                {
                    ToastService.ShowSuccess(TranslationService["Audio_Unlinked"]);
                    await LoadAudios();
                }
                else
                {
                    ToastService.ShowError(TranslationService["Audio_ErrorUnlink"]);
                }
            }
            catch (Exception ex)
            {
                ToastService.ShowError(string.Format(TranslationService["Common_Error"], TranslationService.ReportError(ex)));
            }
        }
    }
}

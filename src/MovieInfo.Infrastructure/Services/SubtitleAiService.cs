using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.Services;

public class SubtitleAiService(
    TinyAsrTranscriptionService transcriptionService,
    GeminiSubtitleTranslator translator,
    AppDataPaths dataPaths) : ISubtitleAiService
{
    public Task<AiTranscribeResult> TranscribeMovieAudioAsync(
        AiTranscribeRequest request,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default) =>
        transcriptionService.TranscribeMovieAudioAsync(request, progress, cancellationToken);

    public Task<AiTranslateResult> TranslateSubtitleTrackAsync(
        AiTranslateRequest request,
        IProgress<(int Percent, string Message)>? progress = null,
        CancellationToken cancellationToken = default) =>
        translator.TranslateSubtitleTrackAsync(request, progress, cancellationToken);

    public Task<ProviderTestResult> TestGeminiConnectionAsync(
        string apiKey,
        string model,
        CancellationToken cancellationToken = default) =>
        translator.TestConnectionAsync(apiKey, model, cancellationToken);

    public IReadOnlyList<TinyAsrLanguageOption> GetSupportedTranscriptionLanguages() =>
        TinyAsrModelCatalog.GetLanguageOptions(dataPaths.ModelsDirectory);

    public IReadOnlyList<TinyAsrCachedModelInfo> GetCachedModels() =>
        transcriptionService.GetCachedModels();

    public bool DeleteCachedModel(string fileName) =>
        transcriptionService.DeleteCachedModel(fileName);
}

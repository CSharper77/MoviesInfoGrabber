namespace MovieInfo.Core.Models;

public enum SubtitleBackgroundStyle
{
    None = 0,
    SoftShadow = 1,
    TranslucentBox = 2,
    OpaqueBox = 3,
    RoundedPill = 4,
    CinemaBar = 5
}

public enum SubtitleAlignment
{
    BottomLeft = 1,
    BottomCenter = 2,
    BottomRight = 3,
    MiddleCenter = 5,
    TopCenter = 8
}

public enum SubtitleDirectionMode
{
    Auto = 0,
    Ltr = 1,
    Rtl = 2
}

public enum SceneOutputFormat
{
    Mp4 = 0,
    Mkv = 1
}

public enum SceneAspectRatio
{
    Original = 0,
    Vertical9x16Blur = 1,
    Vertical9x16Crop = 2,
    Square1x1 = 3,
    Cinema21x9 = 4
}

public enum SceneSaveLocation
{
    MovieFolder = 0,
    ConfiguredOutputDirectory = 1
}

public enum PosterOutroFadeEffect
{
    None = 0,
    FadeInOnly = 1,
    FadeOutOnly = 2,
    FadeInAndOut = 3,
    CrossfadeFromScene = 4
}

public class SubtitleStyleTemplate
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsBuiltIn { get; set; }

    // Typography
    public string FontFamily { get; set; } = "Arial";
    public int FontSize { get; set; } = 46;
    public string TextColorHex { get; set; } = "#FFFFFF";
    public bool Bold { get; set; } = true;
    public bool Italic { get; set; } = false;
    public bool Uppercase { get; set; } = false;

    // Background & Stroke
    public SubtitleBackgroundStyle BackgroundStyle { get; set; } = SubtitleBackgroundStyle.None;
    public string BackgroundColorHex { get; set; } = "#000000";
    public int BackgroundOpacity { get; set; } = 72; // 0..100
    public string OutlineColorHex { get; set; } = "#000000";
    public double OutlineWidth { get; set; } = 2.5;
    public double ShadowDepth { get; set; } = 2.0;

    // Position & Layout
    public SubtitleAlignment Alignment { get; set; } = SubtitleAlignment.BottomCenter;
    public int MarginV { get; set; } = 54;
    public int MarginH { get; set; } = 48;
    public double LetterSpacing { get; set; } = 0;
    public SubtitleDirectionMode DirectionMode { get; set; } = SubtitleDirectionMode.Auto;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public SubtitleStyleTemplate CloneForEdit() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        IsBuiltIn = IsBuiltIn,
        FontFamily = FontFamily,
        FontSize = FontSize,
        TextColorHex = TextColorHex,
        Bold = Bold,
        Italic = Italic,
        Uppercase = Uppercase,
        BackgroundStyle = BackgroundStyle,
        BackgroundColorHex = BackgroundColorHex,
        BackgroundOpacity = BackgroundOpacity,
        OutlineColorHex = OutlineColorHex,
        OutlineWidth = OutlineWidth,
        ShadowDepth = ShadowDepth,
        Alignment = Alignment,
        MarginV = MarginV,
        MarginH = MarginH,
        LetterSpacing = LetterSpacing,
        DirectionMode = DirectionMode,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc
    };
}

public record SubtitleCueItem(
    int Index,
    double StartSeconds,
    double EndSeconds,
    string Text);

public record FontOption(
    string Name,
    string DisplayLabel,
    string Category,
    string CssFamily,
    string SampleText,
    bool IsArabic,
    bool IsCustomUploaded,
    string? FileName = null);

public record SceneCutRequest(
    int MovieId,
    string MovieTitle,
    string SourceMediaPath,
    string? SourceVideoCodec,
    int SourceWidth,
    int SourceHeight,
    double StartSeconds,
    double EndSeconds,
    int AudioTrackOrder,
    int? SubtitleTrackId,
    int SubtitleOffsetMs,
    SubtitleStyleTemplate SubtitleStyle,
    string OutputFileName,
    SceneOutputFormat OutputFormat,
    SceneAspectRatio AspectRatio,
    TranscodeResolution TargetResolution,
    TranscodeVideoCodec VideoCodec,
    int QualityValue,
    string Preset,
    double FadeDurationSeconds,
    bool NormalizeAudio,
    SceneSaveLocation SaveLocation,
    string? ConfiguredOutputDirectory = null,
    bool AppendEmbeddedPosterOutro = false,
    string? EmbeddedPosterPath = null,
    double PosterOutroDurationSeconds = 3.0,
    PosterOutroFadeEffect PosterOutroFade = PosterOutroFadeEffect.FadeInAndOut,
    double PosterOutroFadeSeconds = 0.6);

public record SceneCutResult(
    bool Success,
    string? OutputFilePath,
    string? FileName,
    long OutputFileSizeBytes,
    double DurationSeconds,
    string Message);

public record ExportedClipInfo(
    string FileName,
    string FullPath,
    long FileSizeBytes,
    DateTime CreatedAtUtc,
    string Container,
    double? DurationSeconds = null,
    int? Width = null,
    int? Height = null,
    string? VideoCodec = null,
    string? AudioCodec = null)
{
    public bool IsVertical => Width is > 0 && Height is > 0 && Height > Width;
    public bool IsSquare => Width is > 0 && Height is > 0 && Math.Abs(Width.Value - Height.Value) <= 16;
    public string AspectLabel =>
        IsVertical ? "9:16"
        : IsSquare ? "1:1"
        : Width is > 0 && Height is > 0 && (Width.Value / (double)Height.Value) >= 2.1 ? "21:9"
        : Width is > 0 && Height is > 0 ? "16:9"
        : string.Empty;
}

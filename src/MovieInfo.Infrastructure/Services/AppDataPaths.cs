using Microsoft.Extensions.Configuration;

namespace MovieInfo.Infrastructure.Services;

public class AppDataPaths
{
    public string DataDirectory { get; }
    public string PostersDirectory { get; }
    public string TempDirectory { get; }
    public string ClipsDirectory { get; }
    public string FontsDirectory { get; }
    public string ModelsDirectory { get; }

    public AppDataPaths(IConfiguration configuration)
    {
        var configured = configuration["MovieInfo:DataDirectory"];
        DataDirectory = string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "data"))
            : Path.GetFullPath(configured);

        PostersDirectory = Path.Combine(DataDirectory, "posters");
        TempDirectory = Path.Combine(DataDirectory, "tmp");
        ClipsDirectory = Path.Combine(DataDirectory, "clips");
        FontsDirectory = Path.Combine(DataDirectory, "fonts");
        ModelsDirectory = Path.Combine(DataDirectory, "models", "tinyasr");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(PostersDirectory);
        Directory.CreateDirectory(TempDirectory);
        Directory.CreateDirectory(ClipsDirectory);
        Directory.CreateDirectory(FontsDirectory);
        Directory.CreateDirectory(ModelsDirectory);
    }

    public string GetEmbeddedPosterPath(int movieId, string ext = ".jpg") =>
        Path.Combine(PostersDirectory, $"movie_{movieId}_embedded{ext}");

    public string GetTmdbPosterPath(int movieId, string ext = ".jpg") =>
        Path.Combine(PostersDirectory, $"movie_{movieId}_tmdb{ext}");
}

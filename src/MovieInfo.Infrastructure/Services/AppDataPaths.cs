using Microsoft.Extensions.Configuration;

namespace MovieInfo.Infrastructure.Services;

public class AppDataPaths
{
    public string DataDirectory { get; }
    public string PostersDirectory { get; }
    public string TempDirectory { get; }

    public AppDataPaths(IConfiguration configuration)
    {
        var configured = configuration["MovieInfo:DataDirectory"];
        DataDirectory = string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "data"))
            : Path.GetFullPath(configured);

        PostersDirectory = Path.Combine(DataDirectory, "posters");
        TempDirectory = Path.Combine(DataDirectory, "tmp");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(PostersDirectory);
        Directory.CreateDirectory(TempDirectory);
    }

    public string GetEmbeddedPosterPath(int movieId, string ext = ".jpg") =>
        Path.Combine(PostersDirectory, $"movie_{movieId}_embedded{ext}");

    public string GetTmdbPosterPath(int movieId, string ext = ".jpg") =>
        Path.Combine(PostersDirectory, $"movie_{movieId}_tmdb{ext}");
}

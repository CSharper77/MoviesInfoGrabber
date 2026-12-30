using Microsoft.EntityFrameworkCore;
using MovieInfo.Core.Models;

namespace MovieInfo.Infrastructure.Data;

public class MovieInfoDbContext(DbContextOptions<MovieInfoDbContext> options) : DbContext(options)
{
    public DbSet<AppSettings> AppSettings => Set<AppSettings>();
    public DbSet<MediaLibraryPath> MediaLibraryPaths => Set<MediaLibraryPath>();
    public DbSet<SubtitleProviderConfig> SubtitleProviders => Set<SubtitleProviderConfig>();
    public DbSet<RequiredLanguage> RequiredLanguages => Set<RequiredLanguage>();
    public DbSet<Movie> Movies => Set<Movie>();
    public DbSet<MovieVideoTrack> MovieVideoTracks => Set<MovieVideoTrack>();
    public DbSet<MovieAudioTrack> MovieAudioTracks => Set<MovieAudioTrack>();
    public DbSet<MovieSubtitleTrack> MovieSubtitleTracks => Set<MovieSubtitleTrack>();
    public DbSet<BackgroundJobRecord> BackgroundJobs => Set<BackgroundJobRecord>();
    public DbSet<SubtitleStyleTemplate> SubtitleStyleTemplates => Set<SubtitleStyleTemplate>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<AppSettings>(entity =>
        {
            entity.HasKey(e => e.Id);
        });

        modelBuilder.Entity<MediaLibraryPath>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Path).IsUnique();
        });

        modelBuilder.Entity<SubtitleProviderConfig>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.ProviderKey).IsUnique();
        });

        modelBuilder.Entity<RequiredLanguage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Code).IsUnique();
        });

        modelBuilder.Entity<Movie>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.FilePath).IsUnique();
            entity.HasIndex(e => e.Title);

            entity.HasMany(e => e.VideoTracks)
                .WithOne()
                .HasForeignKey(v => v.MovieId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.AudioTracks)
                .WithOne()
                .HasForeignKey(a => a.MovieId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.SubtitleTracks)
                .WithOne()
                .HasForeignKey(s => s.MovieId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MovieVideoTrack>(entity => entity.HasKey(e => e.Id));
        modelBuilder.Entity<MovieAudioTrack>(entity => entity.HasKey(e => e.Id));
        modelBuilder.Entity<MovieSubtitleTrack>(entity => entity.HasKey(e => e.Id));
        modelBuilder.Entity<BackgroundJobRecord>(entity => entity.HasKey(e => e.Id));
        modelBuilder.Entity<SubtitleStyleTemplate>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Name).IsUnique();
        });
    }
}

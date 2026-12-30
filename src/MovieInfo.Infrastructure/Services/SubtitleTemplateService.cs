using Microsoft.EntityFrameworkCore;
using MovieInfo.Core.Interfaces;
using MovieInfo.Core.Models;
using MovieInfo.Infrastructure.Data;

namespace MovieInfo.Infrastructure.Services;

public class SubtitleTemplateService(IDbContextFactory<MovieInfoDbContext> dbFactory) : ISubtitleTemplateService
{
    public async Task<List<SubtitleStyleTemplate>> GetTemplatesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.SubtitleStyleTemplates
            .AsNoTracking()
            .OrderByDescending(t => !t.IsBuiltIn) // User custom templates surfaced first, then built-ins
            .ThenBy(t => t.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<SubtitleStyleTemplate> SaveTemplateAsync(
        SubtitleStyleTemplate template,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = (template.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
            throw new ArgumentException("Template name cannot be empty.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        SubtitleStyleTemplate? entity = null;
        if (template.Id > 0)
        {
            entity = await db.SubtitleStyleTemplates.FirstOrDefaultAsync(t => t.Id == template.Id, cancellationToken);
        }

        // Prevent overwriting a built-in template in-place; save as a new custom template instead
        if (entity is not null && entity.IsBuiltIn)
        {
            entity = null;
        }

        // Check for duplicate name conflict
        var duplicate = await db.SubtitleStyleTemplates.FirstOrDefaultAsync(
            t => t.Name.ToLower() == trimmedName.ToLower() && (entity == null || t.Id != entity.Id),
            cancellationToken);

        if (duplicate is not null)
        {
            if (duplicate.IsBuiltIn)
                throw new InvalidOperationException($"'{trimmedName}' is a built-in template name. Please choose a different name.");

            // Update the matching existing custom template cleanly
            entity = duplicate;
        }

        if (entity is null)
        {
            entity = new SubtitleStyleTemplate
            {
                CreatedAtUtc = now,
                IsBuiltIn = false
            };
            db.SubtitleStyleTemplates.Add(entity);
        }

        entity.Name = trimmedName;
        entity.Description = (template.Description ?? string.Empty).Trim();
        entity.FontFamily = string.IsNullOrWhiteSpace(template.FontFamily) ? "Arial" : template.FontFamily.Trim();
        entity.FontSize = Math.Clamp(template.FontSize, 14, 120);
        entity.TextColorHex = NormalizeHex(template.TextColorHex, "#FFFFFF");
        entity.Bold = template.Bold;
        entity.Italic = template.Italic;
        entity.Uppercase = template.Uppercase;
        entity.BackgroundStyle = template.BackgroundStyle;
        entity.BackgroundColorHex = NormalizeHex(template.BackgroundColorHex, "#000000");
        entity.BackgroundOpacity = Math.Clamp(template.BackgroundOpacity, 0, 100);
        entity.OutlineColorHex = NormalizeHex(template.OutlineColorHex, "#000000");
        entity.OutlineWidth = Math.Clamp(template.OutlineWidth, 0, 12);
        entity.ShadowDepth = Math.Clamp(template.ShadowDepth, 0, 12);
        entity.Alignment = template.Alignment;
        entity.MarginV = Math.Clamp(template.MarginV, 0, 350);
        entity.MarginH = Math.Clamp(template.MarginH, 0, 300);
        entity.LetterSpacing = Math.Clamp(template.LetterSpacing, -2, 10);
        entity.DirectionMode = template.DirectionMode;
        entity.UpdatedAtUtc = now;

        await db.SaveChangesAsync(cancellationToken);
        return entity;
    }

    public async Task<bool> DeleteTemplateAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var entity = await db.SubtitleStyleTemplates.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (entity is null || entity.IsBuiltIn)
            return false;

        db.SubtitleStyleTemplates.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static string NormalizeHex(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var s = raw.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        return s.Length is 4 or 7 ? s.ToUpperInvariant() : fallback;
    }
}

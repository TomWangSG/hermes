using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

public interface IAppSettingService
{
    /// <summary>
    /// The stored value for a key, or null when it has never been set or was cleared.
    /// </summary>
    /// <remarks>
    /// Null means "fall back to configuration", so a caller treats a blank the same as an
    /// absent row - clearing the field in the Admin screen has to restore the configured
    /// default rather than set the value to empty string.
    /// </remarks>
    Task<string?> GetAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Stores a value, or clears it when <paramref name="value"/> is null or blank.
    /// </summary>
    Task SetAsync(string key, string? value, string actor, CancellationToken ct = default);
}

/// <summary>
/// Operator-editable settings, held in the application database.
/// </summary>
/// <remarks>
/// Not read through IOptions, deliberately. These change while the application is running
/// and must take effect on the next read, whereas IOptions is resolved per scope - and a
/// scope in Blazor Server is the whole circuit, so a tester who changed a value would keep
/// the old one until they reloaded the page.
/// </remarks>
public sealed class AppSettingService(
    IDbContextFactory<HermesContext> contextFactory,
    ILogger<AppSettingService> logger) : IAppSettingService
{
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        AppSetting? setting = await context.AppSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.SettingKey == key, ct)
            .ConfigureAwait(false);

        return string.IsNullOrWhiteSpace(setting?.SettingValue) ? null : setting.SettingValue.Trim();
    }

    public async Task SetAsync(string key, string? value, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        AppSetting? setting = await context.AppSettings
            .FirstOrDefaultAsync(s => s.SettingKey == key, ct)
            .ConfigureAwait(false);

        string? trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        if (setting is null)
        {
            // Nothing stored and nothing to store: adding a row whose value is null would
            // say "someone set this to nothing", which is not what happened.
            if (trimmed is null)
            {
                return;
            }

            context.AppSettings.Add(new AppSetting
            {
                SettingKey = key,
                SettingValue = trimmed,
                ModifiedOn = DateTime.UtcNow,
                ModifiedBy = actor
            });
        }
        else
        {
            setting.SettingValue = trimmed;
            setting.ModifiedOn = DateTime.UtcNow;
            setting.ModifiedBy = actor;
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        logger.LogInformation(
            "{Actor} {Action} the setting {Key}.",
            actor, trimmed is null ? "cleared" : "changed", key);
    }
}

using System.Text.RegularExpressions;
using Hermes.EFContexts;
using Hermes.EFModels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Hermes.Modules.Usage;

/// <summary>Features worth knowing are used, and that leave no other trace.</summary>
/// <remarks>MetricsService.FeatureNames gives each its label on the Metrics tab.</remarks>
public static class TrackedFeature
{
    public const string MetricsExport = "MetricsExport";
    public const string MetricsCopySummary = "MetricsCopySummary";
}

public interface IUsageTracker
{
    /// <summary>Records that a page was shown. Takes the absolute URI NavigationManager reports.</summary>
    Task TrackPageViewAsync(string uri);

    /// <summary>Records one use of a <see cref="TrackedFeature"/>.</summary>
    Task TrackFeatureAsync(string feature);
}

/// <summary>
/// Records page views and feature use for Admin &gt; Metrics. Ported from Garments, where the
/// browser posts each event to the API; here the circuit records them directly.
/// </summary>
/// <remarks>
/// <para>
/// Scoped, so there is one per circuit, and the circuit is the visit. Garments has to
/// invent a visit - a run of activity with no gap over 30 minutes, kept in localStorage -
/// because every request is separate. Blazor Server already holds one connection per
/// open tab, which is the same thing without the guesswork.
/// </para>
/// <para>
/// Best-effort throughout: a failure is logged and swallowed. Nobody should be unable to
/// open a shipment because a page view could not be counted.
/// </para>
/// </remarks>
public sealed partial class UsageTracker(
    IDbContextFactory<HermesContext> contextFactory,
    AuthenticationStateProvider authState,
    NavigationManager navigation,
    ILogger<UsageTracker> logger) : IUsageTracker
{
    public const int MaxNameLength = 200;

    private readonly Guid visitId = Guid.NewGuid();

    public Task TrackPageViewAsync(string uri) =>
        RecordAsync(UsageEventType.PageView, PagePath(navigation.ToBaseRelativePath(uri)));

    public Task TrackFeatureAsync(string feature) =>
        RecordAsync(UsageEventType.Feature, feature);

    /// <summary>
    /// The page a base-relative path shows: no query or fragment, no trailing slash, and
    /// every numeric segment folded to {id}.
    /// </summary>
    /// <remarks>
    /// Folding is what makes "/shipment/1042" and "/shipment/1043" one page on the Metrics
    /// tab rather than a row per shipment ever opened.
    /// </remarks>
    public static string PagePath(string baseRelativePath)
    {
        string path = baseRelativePath.Split('?', '#')[0].Trim('/');
        return "/" + NumericSegment().Replace(path, "{id}");
    }

    private async Task RecordAsync(string eventType, string name)
    {
        try
        {
            AuthenticationState state = await authState.GetAuthenticationStateAsync();
            string? userName = state.User.Identity?.Name;

            // Kestrel supplies no Windows identity locally. Recording "unknown" would put a
            // developer's clicking into the figures as one very busy colleague.
            if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            await using HermesContext context = await contextFactory.CreateDbContextAsync();
            context.UsageEvents.Add(new UsageEvent
            {
                OccurredOn = DateTime.Now,
                UserName = userName,
                VisitId = visitId,
                EventType = eventType,
                Name = name.Length > MaxNameLength ? name[..MaxNameLength] : name
            });
            await context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record {EventType} '{Name}'.", eventType, name);
        }
    }

    [GeneratedRegex(@"(?<=^|/)\d+(?=/|$)")]
    private static partial Regex NumericSegment();
}

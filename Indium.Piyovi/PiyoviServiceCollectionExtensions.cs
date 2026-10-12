using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Indium.Piyovi;

public static class PiyoviServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IPiyoviClient"/> and <see cref="IZplLabelRenderer"/>, bound to
    /// the <c>Piyovi</c> configuration section.
    /// </summary>
    /// <remarks>
    /// The options are validated, but nothing in them is required: an application with
    /// no Piyovi key starts, and <see cref="IPiyoviClient.IsConfigured"/> says so.
    /// </remarks>
    public static IServiceCollection AddPiyovi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PiyoviOptions>()
            .Bind(configuration.GetSection(PiyoviOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddHttpClient<IPiyoviClient, PiyoviClient>((sp, http) =>
        {
            PiyoviOptions options = sp.GetRequiredService<IOptions<PiyoviOptions>>().Value;

            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                http.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
            }

            if (!string.IsNullOrWhiteSpace(options.ApiKey))
            {
                http.DefaultRequestHeaders.Add("X-API-KEY", options.ApiKey);
            }

            http.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
            http.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        });

        services.AddSingleton<IZplLabelRenderer, ZplLabelRenderer>();

        return services;
    }
}

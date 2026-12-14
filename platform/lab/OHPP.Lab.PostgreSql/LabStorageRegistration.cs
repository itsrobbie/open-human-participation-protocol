using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace OHPP.Lab.PostgreSql;

public static class LabStorageRegistration
{
    /// <summary>
    /// Registers the scoped lab adapter with an IMMUTABLE host-bound role.
    /// Resolver Program passes lab_resolver; Bank Program passes lab_bank.
    /// Configuration cannot override the role. Default-off: disabled =>
    /// resolvable but unavailable, no connection opened.
    /// </summary>
    public static IServiceCollection AddOhppLabStorage(
        this IServiceCollection services, IConfiguration configuration, string boundHostRole)
    {
        if (boundHostRole is not (LabStorageDefaults.ResolverRole or LabStorageDefaults.BankRole))
            throw new ArgumentOutOfRangeException(nameof(boundHostRole), "host role must be lab_resolver or lab_bank");
        services.RemoveAll<ILabStorageAdapter>();
        services.AddSingleton<LabStorageAdapter>(_ =>
        {
            var options = new LabStorageOptions();
            configuration.GetSection(LabStorageOptions.SectionName).Bind(options);
            return new LabStorageAdapter(Options.Create(options), boundHostRole);
        });
        services.AddSingleton<ILabStorageAdapter>(sp => sp.GetRequiredService<LabStorageAdapter>());
        // Offer service is Resolver-scoped only (never in Bank host).
        if (boundHostRole == LabStorageDefaults.ResolverRole)
            services.AddSingleton<IStrictOfferService>(sp => new StrictOfferService(sp.GetRequiredService<LabStorageAdapter>()));
        return services;
    }
}

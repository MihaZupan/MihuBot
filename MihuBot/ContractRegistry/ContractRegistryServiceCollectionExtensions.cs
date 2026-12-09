using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MihuBot.Configuration;
using MihuBot.ContractRegistry;
using MihuBot.ContractRegistry.Extraction;

#nullable enable

namespace Microsoft.Extensions.DependencyInjection;

public static class ContractRegistryServiceCollectionExtensions
{
    public static void AddContractRegistryServices(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.IsConfigured(OptionalFeatures.ContractRegistryDatabase))
        {
            return;
        }

        services.AddPooledDbContextFactory<ContractRegistryDbContext>(options =>
        {
            options.UseNpgsql(configuration["ContractRegistry-PostgreSQL:ConnectionString"]);

            // Contract search intentionally probes with an unordered LIMIT (see ContractRegistryStore.SearchAsync).
            options.ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.RowLimitingOperationWithoutOrderByWarning));

            if (!OperatingSystem.IsLinux())
            {
                options.EnableSensitiveDataLogging();
            }
        });

        services.AddSingleton<ContractRegistryStore>();
        services.AddSingleton(_ => new ContractRegistryOfficialClient(configuration["ContractRegistry:ProxyUrl"]));
        services.AddSingleton<ContractRegistryRetentionStore>();

        services.AddSingleton<ContractRegistrySyncService>();
        services.AddHostedService(sp => sp.GetRequiredService<ContractRegistrySyncService>());

        services.AddSingleton<IContractAttachmentTextExtractor, PdfPigTextExtractor>();
        services.AddSingleton<IContractAttachmentTextExtractor, OpenXmlAndPlainTextExtractor>();
        services.AddSingleton<IContractAttachmentTextExtractor, TesseractOcrTextExtractor>();
        services.AddSingleton<IContractAttachmentTextExtractor, AzureDocumentIntelligenceExtractor>();
        services.AddSingleton<AttachmentTextExtractionPipeline>();

        services.AddSingleton<ContractRegistryAttachmentService>();
        services.AddHostedService(sp => sp.GetRequiredService<ContractRegistryAttachmentService>());

        services.AddSingleton<ContractRegistryEmbeddingService>();
        services.AddHostedService(sp => sp.GetRequiredService<ContractRegistryEmbeddingService>());

        services.AddSingleton<ContractRegistryService>();
        services.AddHostedService(sp => sp.GetRequiredService<ContractRegistryService>());
    }
}

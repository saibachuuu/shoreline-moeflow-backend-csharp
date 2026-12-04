using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shoreline.Api;
using Shoreline.Api.Jobs;
using Shoreline.Api.Modules.ArchiveImport;

namespace Shoreline.Tests;

public sealed class ArchiveImportRegistrationTests
{
    // Program.cs registers ProjectImport/Proofread IJobHandler entries before
    // AddArchiveImportServices(). A non-additive registration would be dropped silently,
    // leaving every archive_import job unclaimed forever.
    [Fact]
    public void JobHandlerSurvivesEarlierAdditiveRegistrations()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddProjectImports();
        services.AddArchiveImportServices();

        using var provider = services.BuildServiceProvider();
        Assert.Contains(provider.GetServices<IJobHandler>(),
            handler => handler.Kind == ArchiveImportService.JobKind);
    }
}

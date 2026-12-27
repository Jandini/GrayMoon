using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.GitChanges;

namespace GrayMoon.App;

/// <summary>The services of Branch Activity. Called by <see cref="GrayMoonServiceRegistration"/>.</summary>
public static class BranchActivityServiceRegistration
{
    public static IServiceCollection AddBranchActivity(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<BranchHistoryOptions>(configuration.GetSection(BranchHistoryOptions.SectionName));
        services.AddSingleton<BranchHistoryStore>();
        services.AddScoped<BranchHistoryWorkerClient>();
        services.AddSingleton<IBranchHistoryNotifier, BranchHistoryNotifier>();
        services.AddSingleton<BranchHistoryHydrator>();
        services.AddHostedService(sp => sp.GetRequiredService<BranchHistoryHydrator>());
        services.AddSingleton<IBranchHistoryRefreshSignal>(sp => sp.GetRequiredService<BranchHistoryHydrator>());
        services.AddSingleton<IBranchHistoryCache, BranchHistoryCache>();
        services.AddScoped<ICodeSymbolWorkerClient, CodeSymbolWorkerClient>();
        services.AddSingleton<BranchActivityProjectionStore>();
        services.AddScoped<PendingFilesReader>();
        services.AddScoped<RevisionTreeWorkerClient>();
        services.AddScoped<IWorkspaceBranchActivityQueries, WorkspaceBranchActivityQueries>();
        services.AddScoped<IWorkspaceBranchActivityOperations, WorkspaceBranchActivityOperations>();
        services.AddScoped<BranchActivityBridge>();
        services.AddSingleton<RevisionComparisonCache>();
        services.AddScoped<GitRevisionWorkerClient>();
        services.AddScoped<IHistoricalChangesReadService, HistoricalChangesReadService>();
        services.AddScoped<IUncommittedChangesReadService, UncommittedChangesReadService>();
        services.AddScoped<HistoricalMarkdownRenderer>();
        return services;
    }
}

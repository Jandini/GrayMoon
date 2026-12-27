using System.Net;
using System.Text.Json;
using GrayMoon.App.Api.Endpoints;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.Security;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Tests.BranchHistory;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The endpoints of Branch Activity on a loopback port, over the services of a <see cref="Rig"/>. Read as the browser does.</summary>
internal sealed class ActivityServer : IAsyncDisposable
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly WebApplication _app;

    private ActivityServer(Rig rig, BranchActivityProjectionStore store, WebApplication app)
    {
        Rig = rig;
        Store = store;
        _app = app;
        Http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public Rig Rig { get; }
    public HttpClient Http { get; }
    public BranchActivityProjectionStore Store { get; }

    /// <param name="limits">Null for those of the App.</param>
    public static async Task<ActivityServer> StartAsync(ActivityLimits? limits = null, int maxHeld = 16, Action<DbContextOptionsBuilder>? configureDb = null)
    {
        var rig = await Rig.CreateAsync(configureDb: configureDb);
        var store = new BranchActivityProjectionStore(rig.Ctx.Resolve<IDbContextFactory<AppDbContext>>(), rig.Clock)
        {
            Limits = limits ?? BranchActivityProjectionBuilder.DefaultLimits,
            MaxHeld = maxHeld,
        };
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddScoped(_ => new Scoped(rig.Ctx.CreateScope()));
        builder.Services.AddScoped<IWorkspaceBranchActivityQueries>(sp => new WorkspaceBranchActivityQueries(
            store,
            sp.GetRequiredService<Scoped>().Scope.ServiceProvider.GetRequiredService<RevisionTreeWorkerClient>(),
            sp.GetRequiredService<Scoped>().Scope.ServiceProvider.GetRequiredService<PendingFilesReader>(),
            rig.Cache,
            rig.Ctx.Resolve<IServiceScopeFactory>()));
        var app = builder.Build();
        // In front of every request, as in Program.cs.
        app.UseMiddleware<RequestSecurityMiddleware>();
        app.MapBranchActivityEndpoints();
        await app.StartAsync();
        return new ActivityServer(rig, store, app);
    }

    public string Url(string rest, WorkspaceFeatureContextId? contextId = null, int? workspaceId = null) =>
        $"/api/workspaces/{workspaceId ?? Rig.Ctx.WorkspaceId}/contexts/{(contextId ?? Rig.Workspace).Value}/activity/{rest}";

    public async Task<T> GetAsync<T>(string rest, WorkspaceFeatureContextId? contextId = null)
    {
        using var response = await Http.GetAsync(Url(rest, contextId));
        Assert.True(response.IsSuccessStatusCode, $"{rest}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Web)!;
    }

    public async Task<HttpStatusCode> StatusAsync(string rest, WorkspaceFeatureContextId? contextId = null, int? workspaceId = null)
    {
        using var response = await Http.GetAsync(Url(rest, contextId, workspaceId));
        return response.StatusCode;
    }

    public Task<ActivityManifest> ManifestAsync(WorkspaceFeatureContextId? contextId = null) => GetAsync<ActivityManifest>("manifest", contextId);

    public async Task<Playback> PlayAsync(WorkspaceFeatureContextId? contextId = null)
    {
        var manifest = await ManifestAsync(contextId);
        var pages = new List<ActivityPathPage>();
        for (var i = 0; i < manifest.PathPageCount; i++)
            pages.Add(await GetAsync<ActivityPathPage>($"paths/{manifest.ProjectionGeneration}/{i}", contextId));
        var chunks = new List<ActivityEventChunk>();
        for (var i = 0; i < manifest.ChunkCount; i++)
            chunks.Add(await GetAsync<ActivityEventChunk>($"chunks/{manifest.ProjectionGeneration}/{i}", contextId));
        Assert.All(pages, p => Assert.Equal(manifest.ProjectionGeneration, p.ProjectionGeneration));
        return new Playback(manifest, pages, chunks);
    }

    /// <summary>Another repository in the Workspace of the rig. Its checkouts are <see cref="Rig.Checkout"/> with its name.</summary>
    public async Task<int> AddRepositoryAsync(string name)
    {
        await using var db = await Rig.OpenDbAsync();
        var link = new WorkspaceRepositoryLink
        {
            WorkspaceId = Rig.Ctx.WorkspaceId,
            Repository = new Repository
            {
                ConnectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync(), RepositoryName = name, OrgName = "acme", CloneUrl = $"https://example/{name}.git",
            },
        };
        db.WorkspaceRepositories.Add(link);
        await db.SaveChangesAsync();
        return link.RepositoryId;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await _app.DisposeAsync();
        Store.Dispose();
        await Rig.DisposeAsync();
    }

    private sealed class Scoped(AsyncServiceScope scope) : IAsyncDisposable
    {
        public AsyncServiceScope Scope => scope;
        public ValueTask DisposeAsync() => scope.DisposeAsync();
    }
}

using GrayMoon.App.Api.Endpoints;

namespace GrayMoon.App.Api;

public static class ApiEndpointRegistration
{
    public static IEndpointRouteBuilder MapApiEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapAboutEndpoints();
        routes.MapWorkerEndpoints();
        routes.MapSyncEndpoints();
        routes.MapConnectorEndpoints();
        routes.MapBranchEndpoints();
        routes.MapWorkspaceEndpoints();
        routes.MapWorkspaceOperationsEndpoints();
        routes.MapBranchActivityEndpoints();
        routes.MapSettingsEndpoints();
        return routes;
    }
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using SW.PC.API.Backend.Authorization;
using Xunit;

namespace SW.PC.API.Backend.Tests.Authorization;

public class RequireModulePermissionAttributeTests
{
    private static AuthorizationFilterContext ContextFor(params object[] endpointMetadata)
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        var action = new ActionDescriptor { EndpointMetadata = endpointMetadata.ToList() };
        return new AuthorizationFilterContext(
            new ActionContext(http, new RouteData(), action),
            new List<IFilterMetadata>());
    }

    [Fact]
    public async Task WithoutSession_TheActionIsRejected()
    {
        var context = ContextFor();

        await new RequireModulePermissionAttribute("SettingsView", "view").OnAuthorizationAsync(context);

        Assert.IsType<UnauthorizedResult>(context.Result);
    }

    [Fact]
    public async Task ActionMarkedAllowAnonymous_IsNotRestricted()
    {
        // Imágenes y similares: públicas aunque el permiso esté puesto en la clase del controlador
        var context = ContextFor(new AllowAnonymousAttribute());

        await new RequireModulePermissionAttribute("SettingsView", "view").OnAuthorizationAsync(context);

        Assert.Null(context.Result);
    }
}

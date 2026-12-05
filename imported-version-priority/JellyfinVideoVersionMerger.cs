using System.Reflection;
using System.Security.Claims;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ImportedVersionPriority;

/// <summary>Uses Jellyfin's native version-group action instead of writing a second merge implementation.</summary>
public sealed class JellyfinVideoVersionMerger : IVideoVersionMerger
{
    private const string ControllerName = "Jellyfin.Api.Controllers.VideosController";
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly Lazy<(Type Controller, MethodInfo Merge)> _action;

    public JellyfinVideoVersionMerger(
        IServiceScopeFactory scopeFactory,
        IActionDescriptorCollectionProvider actionDescriptors)
    {
        _scopeFactory = scopeFactory;
        _action = new Lazy<(Type, MethodInfo)>(() =>
        {
            var controller = actionDescriptors.ActionDescriptors.Items
                .OfType<ControllerActionDescriptor>()
                .Select(action => action.ControllerTypeInfo.AsType())
                .Distinct()
                .SingleOrDefault(type => type.FullName == ControllerName);

            if (controller is null || !typeof(ControllerBase).IsAssignableFrom(controller))
            {
                throw new NotSupportedException("The installed Jellyfin server does not expose VideosController.");
            }

            var method = controller.GetMethod("MergeVersions", new[] { typeof(Guid[]) });
            if (method is null || method.IsStatic || method.ReturnType != typeof(Task<ActionResult>))
            {
                throw new NotSupportedException("The installed Jellyfin server has an incompatible VideosController.MergeVersions signature.");
            }

            return (controller, method);
        });
    }

    public async Task MergeAsync(Guid[] ids, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (controllerType, method) = _action.Value;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var controller = (ControllerBase)scope.ServiceProvider.GetRequiredService(controllerType);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                RequestAborted = cancellationToken,
                User = new ClaimsPrincipal(new ClaimsIdentity())
            }
        };

        var action = method.CreateDelegate<Func<Guid[], Task<ActionResult>>>(controller);
        var result = await action(ids).ConfigureAwait(false);
        if (result is not NoContentResult)
        {
            var status = (result as IStatusCodeActionResult)?.StatusCode;
            var detail = (result as ObjectResult)?.Value;
            throw new InvalidOperationException(
                $"Jellyfin VideosController.MergeVersions failed: {status?.ToString() ?? result?.GetType().Name ?? "null result"}. {detail}");
        }
    }
}

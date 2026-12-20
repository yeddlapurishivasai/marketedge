using Microsoft.AspNetCore.Mvc.ApplicationModels;

namespace MarketEdge.Api.Controllers;

// Keep the old integrations in source, but don't expose their workload or listener routes.
public sealed class PaperPortfolioRoutes : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers.ToArray())
        {
            var type = controller.ControllerType.AsType();
            if (type == typeof(PortfolioAgentController) || type == typeof(TelegramSettingsController)
                || type == typeof(TelegramOutboxController))
                application.Controllers.Remove(controller);
            else if (type == typeof(PortfoliosController))
                foreach (var action in controller.Actions.Where(a => a.ActionName is
                    nameof(PortfoliosController.QueueTelegramTest)
                    or nameof(PortfoliosController.TelegramDeliveries)).ToArray())
                    controller.Actions.Remove(action);
        }
    }
}

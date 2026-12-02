using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace ShokoScraper.Plugin.Web;

/// <summary>
///   Turns an exception in the plugin's API into a logged "Shoko Scraper:" error and a JSON answer the page can show,
///   instead of an anonymous unhandled exception in Kestrel's log.
/// </summary>
public sealed class ApiExceptionFilter(ILogger<ApiExceptionFilter> logger) : IExceptionFilter
{
    /// <inheritdoc />
    public void OnException(ExceptionContext context)
    {
        var request = context.HttpContext.Request;
        logger.LogError(context.Exception, "Shoko Scraper: the API request {Method} {Path} failed.", request.Method, request.Path.Value);
        context.Result = new ContentResult
        {
            Content = JsonSerializer.Serialize(new { Errors = new { Server = new[] { $"{context.Exception.GetType().Name}: {context.Exception.Message}" } } }, ShokoScraperApiController.Json),
            ContentType = "application/json; charset=utf-8",
            StatusCode = 500,
        };
        context.ExceptionHandled = true;
    }
}

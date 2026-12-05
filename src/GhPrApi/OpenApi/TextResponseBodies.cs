using System.Globalization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace GhPrApi.OpenApi;

/// <summary>
/// Documents the Markdown and HTML bodies of the format-negotiated report route, which its
/// <c>Produces</c> declarations cannot carry next to the JSON and Problem Details ones.
/// </summary>
/// <remarks>
/// Several <c>Produces</c> declarations per status code are the framework's way to describe this,
/// but Microsoft.AspNetCore.OpenApi 10.x builds one response per declaration, keyed by status
/// code, and the runtime decides how many declarations it gets: ASP.NET Core 10's ApiExplorer
/// keeps only the last per status code, and ASP.NET Core 11's keeps them all, on which the 10.x
/// generator throws and /openapi/v1.json returns 500. The app runs on the newest installed runtime
/// (RollForward in Directory.Build.props), so the route declares one body per status code and this
/// endpoint operation transformer adds the text ones. Replace it with <c>Produces</c> declarations
/// when the project targets net11.0, whose Microsoft.AspNetCore.OpenApi merges them.
/// </remarks>
internal static class TextResponseBodies
{
    private static readonly string[] ContentTypes = ["text/markdown", "text/html"];

    /// <summary>
    /// Returns a transformer that adds the text bodies to the responses for
    /// <paramref name="statusCodes"/>.
    /// </summary>
    /// <remarks>
    /// A status code the operation does not declare is skipped rather than added, so the route's
    /// <c>Produces</c> declarations stay the one place that says which status codes exist.
    /// </remarks>
    public static Func<OpenApiOperation, OpenApiOperationTransformerContext, CancellationToken, Task> For(
        params int[] statusCodes) =>
        async (operation, context, cancellationToken) =>
        {
            foreach (var statusCode in statusCodes)
            {
                if (operation.Responses?.GetValueOrDefault(statusCode.ToString(CultureInfo.InvariantCulture))
                    is not OpenApiResponse response)
                {
                    continue;
                }

                response.Content ??= new Dictionary<string, OpenApiMediaType>();
                foreach (var contentType in ContentTypes)
                {
                    response.Content[contentType] = new OpenApiMediaType
                    {
                        Schema = await context
                            .GetOrCreateSchemaAsync(typeof(string), cancellationToken: cancellationToken)
                            .ConfigureAwait(false),
                    };
                }
            }
        };
}

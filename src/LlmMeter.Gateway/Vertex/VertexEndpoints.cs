using System.Text.RegularExpressions;
using LlmMeter.Gateway.Proxy;
using Microsoft.Extensions.Options;

namespace LlmMeter.Gateway.Vertex;

public static partial class VertexEndpoints
{
    /// <summary>
    /// The paths Google's SDK builds: without a project if the client has only an API key, with one if it
    /// was given a project. Either way, the request goes to the project in the gateway's configuration.
    /// </summary>
    public static void MapVertex(this RouteGroupBuilder google)
    {
        foreach (var version in new[] { "v1", "v1beta1" })
        {
            google.MapPost($"/{version}/publishers/google/models/{{target}}", (HttpContext context, string target) =>
                HandleAsync(context, version, target));
            google.MapPost($"/{version}/projects/{{project}}/locations/{{location}}/publishers/google/models/{{target}}",
                (HttpContext context, string project, string location, string target, IOptions<VertexOptions> options) =>
                    project == options.Value.Project && location == options.Value.Location
                        ? HandleAsync(context, version, target)
                        : new GatewayError(403, "project_not_allowed", $"LLM Meter does not call project '{project}' in '{location}'. It uses the project and location from its own configuration, so leave both out of the client.")
                            .WriteAsync(context, Provider.Google));
        }
    }

    private static Task HandleAsync(HttpContext context, string version, string target)
    {
        var services = context.RequestServices;
        if (Target().Match(target) is not { Success: true } match)
        {
            return NotSupported(context);
        }

        var model = match.Groups["model"].Value;
        var action = match.Groups["action"].Value;
        var options = services.GetRequiredService<IOptions<VertexOptions>>().Value;
        var path = $"/{version}/projects/{options.Project}/locations/{options.Location}/publishers/google/models/{model}:{action}";
        return action switch
        {
            "generateContent" => Meter(stream: false),
            "streamGenerateContent" => Meter(stream: true),
            "countTokens" => services.GetRequiredService<FreeProxy>().HandleAsync(context, Provider.Google, path),
            _ => NotSupported(context),
        };

        Task Meter(bool stream) =>
            services.GetRequiredService<MeteredProxy>().HandleAsync(context, MeteredApi.GenerateContent, new UrlTarget(path, model, stream));
    }

    private static Task NotSupported(HttpContext context) =>
        GatewayError.EndpointNotSupported(context.Request).WriteAsync(context, Provider.Google);

    // Strict, because the model becomes part of a URL that is called with the gateway's credentials.
    [GeneratedRegex("^(?<model>[a-z0-9][a-z0-9.-]*):(?<action>[a-zA-Z]+)$")]
    private static partial Regex Target();
}

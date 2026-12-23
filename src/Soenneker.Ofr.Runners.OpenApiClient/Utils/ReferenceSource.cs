using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Linq;
using static Soenneker.Ofr.Runners.OpenApiClient.Utils.OpenApi;
using System.Text.RegularExpressions;

namespace Soenneker.Ofr.Runners.OpenApiClient.Utils;

internal sealed class ReferenceSource(ILogger<ReferenceSource> logger, IConfiguration configuration)
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        DefaultRequestHeaders =
        {
            { "Accept", "application/json, text/html, */*" }
        },
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 32 * 1024 * 1024
    };

    internal async Task<JsonObject> Load(CancellationToken token)
    {
        var root = new Uri(configuration["Ofr:ClientGenerationUrl"] ?? "https://www.financialresearch.gov/short-term-funding-monitor/api/");
        string index = await Get(root, token);
        var paths = new JsonObject();
        var schemas = new JsonObject();
        foreach (Match entry in Regex.Matches(index, @"href=""(/short-term-funding-monitor/api-specs/[\w-]+/)""[^>]*>\s*(/[\w/-]+/)\s*</a>", RegexOptions.IgnoreCase))
        {
            string path = entry.Groups[2].Value.TrimEnd('/');
            if (!paths.ContainsKey(path))
                Add(paths, schemas, path, await Get(new Uri(root, entry.Groups[1].Value), token));
        }
        return Document(paths, schemas);
    }

    internal static void Add(JsonObject paths, JsonObject schemas, string path, string html)
    {
        string name = string.Concat(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => char.ToUpperInvariant(s[0]) + s[1..]));
        var parameters = new JsonArray();
        foreach (Match parameter in Regex.Matches(html, @"(?is)<li>\s*<strong>\s*(\w+)\s*-\s*</strong>(.*?)</li>"))
        {
            string key = parameter.Groups[1].Value;
            string details = WebUtility.HtmlDecode(Regex.Replace(parameter.Groups[2].Value, "<[^>]+>", "")).Trim();
            var item = Parameter(key, "query", Type(key == "remove_nulls" ? "boolean" : "string"), details.Contains("parameter is required", StringComparison.OrdinalIgnoreCase));
            item["description"] = details;
            if (!parameters.Any(p => p!["name"]!.ToString() == key))
                parameters.Add((JsonNode)item);
        }
        if (parameters.Count == 0)
            throw new InvalidDataException($"No documented parameters for {path}.");
        Match example = Regex.Match(html, @"(?is)<pre\b[^>]*>\s*([\[{].*?)</pre>");
        if (!example.Success)
            throw new InvalidDataException($"Missing response example for {path}.");
        JsonNode sample = ReadExample(WebUtility.HtmlDecode(example.Groups[1].Value));
        JsonObject response;
        if (sample is JsonObject map && map.Count != 0 && map.All(p => p.Value is JsonObject))
        {
            // The response keys are the submitted identifiers, not fixed property names.
            var model = Shape(map.First().Value);
            schemas[name + "Entry"] = model;
            response = Type("object");
            response["additionalProperties"] = Ref(name + "Entry");
        }
        else
            response = Shape(sample);
        if (response["type"]?.ToString() == "object")
        {
            schemas[name + "Result"] = response;
            response = Ref(name + "Result");
        }
        else if (response["items"]?["type"]?.ToString() == "object")
        {
            schemas[name + "Item"] = response["items"]!.DeepClone();
            response = ArrayOf(Ref(name + "Item"));
        }
        else
            schemas[name + "Result"] = response.DeepClone();
        paths[path] = new JsonObject { ["get"] = Operation("Get" + name, response, parameters) };
    }

    private static JsonNode ReadExample(string text)
    {
        // OFR abbreviates long examples with ellipses, sometimes inside nested objects.
        var marker = Regex.Match(text, @"(?m)^\s*(?:\.\.\.|…)\s*,?\s*$");
        if (marker.Success)
        {
            text = text[..marker.Index].TrimEnd().TrimEnd(',');
            var close = new System.Collections.Generic.Stack<char>();
            foreach (Match part in Regex.Matches(text, @"""(?:\\.|[^""\\])*""|[\[\]{}]"))
            {
                char c = part.Value[0];
                if (c is '{' or '[')
                    close.Push(c == '{' ? '}' : ']');
                else if (c is '}' or ']')
                    close.Pop();
            }
            text += new string(close.ToArray());
        }
        return JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions { AllowTrailingCommas = true })
            ?? throw new InvalidDataException("Empty response.");
    }

    private static JsonObject Shape(JsonNode? node)
    {
        if (node is JsonObject fields)
        {
            var properties = new JsonObject();
            foreach (var (key, value) in fields)
                properties[key] = Shape(value);
            return Model(properties);
        }
        if (node is JsonArray list)
        {
            if (list.Count == 0 || list.Select(x => x?.GetValueKind()).Distinct().Count() > 1)
                return ArrayOf(new JsonObject());
            return ArrayOf(Shape(list[0]));
        }
        return node?.GetValueKind() switch
        {
            System.Text.Json.JsonValueKind.String => Type("string"),
            System.Text.Json.JsonValueKind.Number => Type("number"),
            System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => Type("boolean"),
            _ => new JsonObject()
        };
    }

    private async Task<string> Get(Uri uri, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt) + Random.Shared.NextDouble());
            try
            {
                using HttpResponseMessage response = await Client.GetAsync(uri, token);
                if (response.Headers.RetryAfter is { } retry)
                    delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow ?? delay;
                response.EnsureSuccessStatusCode();
                string text = await response.Content.ReadAsStringAsync(token);
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidDataException($"Incomplete documentation at {uri}.");
                return text;
            }
            catch (Exception e) when (attempt < 4 && !token.IsCancellationRequested && e is
                (HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
                or TaskCanceledException or InvalidDataException))
            {
                if (delay > TimeSpan.FromMinutes(2))
                    throw;
                logger.LogWarning(e, "Retrying {Page} after attempt {Attempt}", uri, attempt);
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), token);
            }
        }
    }
}









// Copyright (C) Microsoft Corporation. All rights reserved.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.CopilotStudio.Sync.Dataverse;

namespace Microsoft.CopilotStudio.Sync.UnitTests;

internal sealed class DataverseConnectorTable : HttpMessageHandler
{
    private static readonly Regex ConnectorRowPath = new(@"/api/data/v9\.2/connectors\((?<id>[0-9a-fA-F-]{36})\)$", RegexOptions.CultureInvariant);

    private static readonly Regex ConnectorIdClause = new(@"connectorid eq (?<id>[0-9a-fA-F-]{36})", RegexOptions.CultureInvariant);

    private static readonly Regex InternalIdClause = new(@"connectorinternalid eq '(?<id>(?:[^']|'')*)'", RegexOptions.CultureInvariant);

    private readonly Dictionary<Guid, JsonObject> _rows = new();

    private long _lastVersion = 100;

    internal sealed record Request(HttpMethod Method, string Url, JsonObject? Body, string? IfMatch);

    internal List<Request> Requests { get; } = new();

    internal Action? AfterQuery { get; set; }

    internal SyncDataverseClient CreateClient() => DataverseTestClient.Create(this);

    internal long Seed(CustomConnectorMetadata connector) => Store(connector.ConnectorId, JsonSerializer.SerializeToNode(connector)?.AsObject() ?? throw new Xunit.Sdk.XunitException("Expected a connector row."));

    internal CustomConnectorMetadata Stored(Guid connectorId) => _rows[connectorId].Deserialize<CustomConnectorMetadata>() ?? throw new Xunit.Sdk.XunitException("Expected a stored connector.");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = Uri.UnescapeDataString((request.RequestUri ?? throw new Xunit.Sdk.XunitException("Expected a request URI.")).ToString());
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))?.AsObject();
        var ifMatch = request.Headers.TryGetValues("If-Match", out var ifMatches) ? string.Join(",", ifMatches) : null;
        var representation = request.Headers.TryGetValues("Prefer", out var preferences) && preferences.Contains("return=representation");
        var path = url.Split('?')[0];
        var row = ConnectorRowPath.Match(path);
        Requests.Add(new Request(request.Method, url, body, ifMatch));

        return request.Method.Method switch
        {
            "GET" when path.EndsWith("/EntityDefinitions(LogicalName='connector')", StringComparison.Ordinal) => Json(HttpStatusCode.OK, new JsonObject { ["IsOptimisticConcurrencyEnabled"] = true }),
            "GET" when path.EndsWith("/connectors", StringComparison.Ordinal) => Queried(Json(HttpStatusCode.OK, new JsonObject { ["value"] = new JsonArray(Query(url).Select(Representation).ToArray<JsonNode?>()) })),
            "GET" when row.Success => _rows.TryGetValue(Guid.Parse(row.Groups["id"].Value), out var stored) ? Json(HttpStatusCode.OK, Representation(stored)) : DoesNotExist(),
            "POST" when path.EndsWith("/connectors", StringComparison.Ordinal) => Create(body, representation),
            "PATCH" when row.Success => Update(Guid.Parse(row.Groups["id"].Value), body, ifMatch, representation),
            _ => Error(HttpStatusCode.BadRequest, "0x80040216", $"Dataverse does not serve {request.Method} {url}."),
        };
    }

    private IEnumerable<JsonObject> Query(string url)
    {
        var connectorIds = ConnectorIdClause.Matches(url).Select(match => Guid.Parse(match.Groups["id"].Value)).ToHashSet();
        var internalIds = InternalIdClause.Matches(url).Select(match => match.Groups["id"].Value.Replace("''", "'", StringComparison.Ordinal)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return _rows.Where(stored => connectorIds.Contains(stored.Key) || internalIds.Contains(stored.Value["connectorinternalid"]?.GetValue<string>() ?? string.Empty)).Select(stored => stored.Value);
    }

    private HttpResponseMessage Queried(HttpResponseMessage response)
    {
        AfterQuery?.Invoke();

        return response;
    }

    private HttpResponseMessage Create(JsonObject? body, bool representation)
    {
        if (body?["connectorid"]?.GetValue<string>() is not { } connectorId || !HoldsPolicyArray(body))
        {
            return UnexpectedError();
        }

        var row = body.DeepClone().AsObject();
        Store(Guid.Parse(connectorId), row);

        return representation ? Json(HttpStatusCode.Created, Representation(row)) : new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private HttpResponseMessage Update(Guid connectorId, JsonObject? body, string? ifMatch, bool representation)
    {
        if (!_rows.TryGetValue(connectorId, out var row))
        {
            return DoesNotExist();
        }

        if (ifMatch is not null && ifMatch != "*")
        {
            return body?.ContainsKey("iconblob") == true
                ? Error(HttpStatusCode.BadRequest, "0x8006088d", "HTTP 400 Bad Request. Optimistic concurrency isn't enabled for entity type ImageDescriptor. The IfVersionMatches value of ConcurrencyBehavior can only be used if optimistic concurrency is enabled. (0x8006088d)")
                : Error(HttpStatusCode.PreconditionFailed, "0x80060882", "The version of the existing record doesn't match the RowVersion property provided.");
        }

        if (body is null || !body.ContainsKey("openapidefinition") || !HoldsPolicyArray(body))
        {
            return UnexpectedError();
        }

        foreach (var (column, value) in body)
        {
            row[column] = value?.DeepClone();
        }

        Store(connectorId, row);

        return representation ? Json(HttpStatusCode.OK, Representation(row)) : new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private long Store(Guid connectorId, JsonObject row)
    {
        row["policytemplateinstances"] ??= "[]";
        row["versionnumber"] = ++_lastVersion;
        _rows[connectorId] = row;

        return _lastVersion;
    }

    private static bool HoldsPolicyArray(JsonObject body) => body["policytemplateinstances"] is not { } policies || JsonNode.Parse(policies.GetValue<string>()) is JsonArray;

    private static JsonObject Representation(JsonObject row)
    {
        var representation = row.DeepClone().AsObject();
        representation["@odata.etag"] = $"W/\"{row["versionnumber"]}\"";

        return representation;
    }

    private static HttpResponseMessage UnexpectedError() => Error(HttpStatusCode.BadRequest, "0x80040216", "An unexpected error occurred.");

    private static HttpResponseMessage DoesNotExist() => Error(HttpStatusCode.NotFound, "0x80040217", "connector Does Not Exist");

    private static HttpResponseMessage Error(HttpStatusCode status, string code, string message) => Json(status, new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode payload) => new(status) { Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json") };
}

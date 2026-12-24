// Copyright (C) Microsoft Corporation. All rights reserved.

using Microsoft.Agents.ObjectModel;
using Microsoft.Agents.Platform.Content;
using Moq;
using System.Net;
using System.Text.Json;
using Xunit;

namespace Microsoft.CopilotStudio.Sync.UnitTests;

public class SyncEndpointTrustTests
{
    private const string Organization = "https://contoso.crm.dynamics.com/";
    private const string Gateway = "https://powervamg.us-il106.gateway.prod.island.powerapps.com/";

    private static readonly EndpointTrustCorpus Corpus = LoadCorpus();

    public static TheoryData<string> TrustedDataverseEndpoints => ToTheoryData(Corpus.Dataverse.Trusted);

    public static TheoryData<string> UntrustedDataverseEndpoints => ToTheoryData(Corpus.Dataverse.Untrusted);

    public static TheoryData<string> TrustedAgentManagementEndpoints => ToTheoryData(Corpus.AgentManagement.Trusted);

    public static TheoryData<string> UntrustedAgentManagementEndpoints => ToTheoryData(Corpus.AgentManagement.Untrusted);

    [Theory]
    [MemberData(nameof(TrustedDataverseEndpoints))]
    public void RequireTrustedDataverseEndpoint_DataverseOrganization_IsReturned(string endpoint)
    {
        var uri = SyncEndpointTrust.AbsoluteUriOf(endpoint);

        Assert.Same(uri, SyncEndpointTrust.RequireTrustedDataverseEndpoint(uri));
    }

    [Theory]
    [MemberData(nameof(UntrustedDataverseEndpoints))]
    public void RequireTrustedDataverseEndpoint_OtherHost_IsRefused(string endpoint)
    {
        Assert.Throws<UntrustedEndpointException>(() => SyncEndpointTrust.RequireTrustedDataverseEndpoint(SyncEndpointTrust.AbsoluteUriOf(endpoint)));
    }

    [Theory]
    [MemberData(nameof(TrustedAgentManagementEndpoints))]
    public void RequireTrustedAgentManagementEndpoint_IslandGateway_IsReturned(string endpoint)
    {
        var uri = SyncEndpointTrust.AbsoluteUriOf(endpoint);

        Assert.Same(uri, SyncEndpointTrust.RequireTrustedAgentManagementEndpoint(uri));
    }

    [Theory]
    [MemberData(nameof(UntrustedAgentManagementEndpoints))]
    public void RequireTrustedAgentManagementEndpoint_OtherHost_IsRefused(string endpoint)
    {
        Assert.Throws<UntrustedEndpointException>(() => SyncEndpointTrust.RequireTrustedAgentManagementEndpoint(SyncEndpointTrust.AbsoluteUriOf(endpoint)));
    }

    [Fact]
    public void RequireTrustedEndpoint_MissingOrRelativeEndpoint_IsRefused()
    {
        Assert.Throws<UntrustedEndpointException>(() => SyncEndpointTrust.RequireTrustedDataverseEndpoint(null));
        Assert.Throws<UntrustedEndpointException>(() => SyncEndpointTrust.RequireTrustedDataverseEndpoint(new Uri("/api/data/v9.2", UriKind.Relative)));
        Assert.Throws<UntrustedEndpointException>(() => SyncEndpointTrust.RequireTrustedAgentManagementEndpoint(null));
    }

    [Theory]
    [InlineData(Gateway)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void RequireTrustedConnectionEndpoints_TrustedOrganizationWithTrustedOrBlankGateway_IsAccepted(string? agentManagementUrl)
    {
        Assert.Null(Record.Exception(() => SyncEndpointTrust.RequireTrustedConnectionEndpoints(Organization, agentManagementUrl)));
    }

    [Theory]
    [InlineData(null, Gateway, "The Dataverse endpoint")]
    [InlineData("", Gateway, "The Dataverse endpoint")]
    [InlineData("not a url", Gateway, "The Dataverse endpoint")]
    [InlineData("https://attacker.example/", Gateway, "The Dataverse endpoint")]
    [InlineData(Organization, "https://attacker.example/", "The Copilot Studio agent management endpoint")]
    [InlineData(Organization, "not a url", "The Copilot Studio agent management endpoint")]
    public void RequireTrustedConnectionEndpoints_MissingOrUntrustedEndpoint_IsRefused(string? dataverseUrl, string agentManagementUrl, string expectedMessageStart)
    {
        var refusal = Assert.Throws<UntrustedEndpointException>(() => SyncEndpointTrust.RequireTrustedConnectionEndpoints(dataverseUrl, agentManagementUrl));

        Assert.StartsWith(expectedMessageStart, refusal.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://contoso.crm.dynamics.com/api/data/v9.2/bots", Organization, true)]
    [InlineData("https://CONTOSO.crm.dynamics.com/api/data/v9.2/bots", Organization, true)]
    [InlineData("HTTPS://contoso.crm.dynamics.com/api/data/v9.2/bots", Organization, true)]
    [InlineData("https://contoso.crm.dynamics.com./api/data/v9.2/bots", Organization, true)]
    [InlineData("https://contoso.crm.dynamics.com:443/api/data/v9.2/bots", Organization, true)]
    [InlineData("http://localhost:5000/api/data/v9.2/bots", "http://localhost:5000/", true)]
    [InlineData("http://contoso.crm.dynamics.com/api/data/v9.2/bots", Organization, false)]
    [InlineData("https://other.crm.dynamics.com/api/data/v9.2/bots", Organization, false)]
    [InlineData("https://contoso.crm.dynamics.com:8443/api/data/v9.2/bots", Organization, false)]
    [InlineData("https://contoso.crm.dynamics.com.attacker.example/api/data/v9.2/bots", Organization, false)]
    public void IsSameOrigin_ComparesSchemeHostAndPort(string request, string endpoint, bool expected)
    {
        Assert.Equal(expected, SyncEndpointTrust.IsSameOrigin(new Uri(request), new Uri(endpoint)));
    }

    [Theory]
    [InlineData("https://contoso.crm.dynamics.com/api/data/v9.2/bots?$top=1")]
    [InlineData("https://CONTOSO.crm.dynamics.com:443/api/data/v9.2/WhoAmI")]
    public void RequireDataverseOrigin_RequestToTheOrganization_IsReturned(string request)
    {
        var uri = new Uri(request);

        Assert.Same(uri, SyncEndpointTrust.RequireDataverseOrigin(uri, new Uri(Organization)));
    }

    [Theory]
    [InlineData("https://other.crm.dynamics.com/api/data/v9.2/bots", Organization)]
    [InlineData("https://attacker.example/api/data/v9.2/bots", Organization)]
    [InlineData("http://contoso.crm.dynamics.com/api/data/v9.2/bots", Organization)]
    [InlineData("https://attacker.example/api/data/v9.2/bots", "https://attacker.example/")]
    public void RequireDataverseOrigin_RequestElsewhere_IsRefused(string request, string organization)
    {
        Assert.Throws<UntrustedEndpointException>(() => SyncEndpointTrust.RequireDataverseOrigin(new Uri(request), new Uri(organization)));
    }

    [Fact]
    public async Task GetComponentsAsync_UntrustedAgentManagementEndpoint_SendsNoRequest()
    {
        var island = new RecordingHandler();
        var service = CreateIslandService("https://attacker.example/", Mock.Of<IContentAuthoringService>(), island);

        await Assert.ThrowsAsync<UntrustedEndpointException>(() => service.GetComponentsAsync(new AuthoringOperationContext(null, new CdsOrganizationInfo(), new BotReference("environment-id", Guid.NewGuid()), null, false), null, CancellationToken.None));

        Assert.Empty(island.Requests);
    }

    [Fact]
    public async Task SaveChangesAsync_UntrustedAgentManagementEndpoint_SavesNothing()
    {
        var island = new RecordingHandler();
        var contentAuthoring = new Mock<IContentAuthoringService>();
        var service = CreateIslandService("https://attacker.example/", contentAuthoring.Object, island);

        await Assert.ThrowsAsync<UntrustedEndpointException>(() => service.SaveChangesAsync(new AuthoringOperationContext(null, new CdsOrganizationInfo(), new BotReference("environment-id", Guid.NewGuid()), null, false), new PvaComponentChangeSet(Enumerable.Empty<BotComponentChange>(), null, "change-token"), CancellationToken.None));

        contentAuthoring.VerifyNoOtherCalls();
        Assert.Empty(island.Requests);
    }

    private static IslandControlPlaneService CreateIslandService(string baseEndpoint, IContentAuthoringService contentAuthoring, RecordingHandler island)
    {
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(island, disposeHandler: false));
        var service = new IslandControlPlaneService(Mock.Of<ISyncAuthProvider>(), contentAuthoring, isIslandPreauthorized: true, httpClientFactory.Object);
        service.SetConnectionContext(baseEndpoint, CoreServicesClusterCategory.Prod);
        return service;
    }

    private static TheoryData<string> ToTheoryData(IEnumerable<string> endpoints)
    {
        var data = new TheoryData<string>();
        foreach (var endpoint in endpoints)
        {
            data.Add(endpoint);
        }

        return data;
    }

    private static EndpointTrustCorpus LoadCorpus()
    {
        using var stream = typeof(SyncEndpointTrustTests).Assembly.GetManifestResourceStream($"{typeof(SyncEndpointTrustTests).Assembly.GetName().Name}.TestData.EndpointTrustCorpus.json") ?? throw new InvalidOperationException("The endpoint trust corpus is not embedded.");
        return JsonSerializer.Deserialize<EndpointTrustCorpus>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("The endpoint trust corpus is empty.");
    }

    private sealed record EndpointTrustCorpus(EndpointCases Dataverse, EndpointCases AgentManagement);

    private sealed record EndpointCases(string[] Trusted, string[] Untrusted);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri?> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}

// Copyright (C) Microsoft Corporation. All rights reserved.

namespace Microsoft.PowerPlatformLS.UnitTests.Impl.PullAgent
{
    using Microsoft.CopilotStudio.Sync;
    using Microsoft.PowerPlatformLS.Impl.PullAgent.Auth;
    using Moq;
    using System;
    using System.Collections.Generic;
    using System.Net;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Xunit;

    public class TokenDestinationTrustTests
    {
        private const string DataverseToken = "dataverse-token";
        private const string CopilotStudioToken = "copilot-studio-token";

        [Fact]
        public async Task LspSyncAuthProvider_UntrustedHttpsAudience_GetsNoToken()
        {
            await Assert.ThrowsAsync<UntrustedEndpointException>(() => new LspSyncAuthProvider(CreateTokenManager()).AcquireTokenAsync(new Uri("https://attacker.example/")));
        }

        [Theory]
        [InlineData("api://a522f059-bb65-47c0-8934-7db6e5286414", CopilotStudioToken)]
        [InlineData("https://contoso.crm.dynamics.com/", DataverseToken)]
        public async Task LspSyncAuthProvider_TrustedAudience_GetsItsToken(string audience, string expectedToken)
        {
            Assert.Equal(expectedToken, await new LspSyncAuthProvider(CreateTokenManager()).AcquireTokenAsync(new Uri(audience)));
        }

        [Fact]
        public void LspDataverseHttpClientAccessor_UntrustedDataverseUrl_CreatesNoClient()
        {
            var accessor = new LspDataverseHttpClientAccessor(Mock.Of<ISyncAuthProvider>());
            accessor.SetDataverseUrl(new Uri("https://attacker.example/"));

            Assert.Throws<UntrustedEndpointException>(() => accessor.CreateClient());
        }

        [Fact]
        public async Task LspDataverseHttpClientAccessor_RequestToAnotherHost_AcquiresNoToken()
        {
            var authProvider = new Mock<ISyncAuthProvider>();
            var accessor = new LspDataverseHttpClientAccessor(authProvider.Object);
            accessor.SetDataverseUrl(new Uri("https://contoso.crm.dynamics.com/"));
            using var client = accessor.CreateClient();

            await Assert.ThrowsAsync<UntrustedEndpointException>(() => client.GetAsync("https://attacker.example/api/data/v9.2/bots"));

            authProvider.Verify(provider => provider.AcquireTokenAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task AuthorizeCopilotStudioRequestHandler_IslandGateway_ReceivesTheCopilotStudioToken()
        {
            var recorder = new RecordingHandler();
            using var invoker = new HttpMessageInvoker(CreateHandler(recorder));

            using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://powervamg.us-il106.gateway.prod.island.powerapps.com/api/botmanagement/v1/environments/environment-id/bots"), CancellationToken.None);

            Assert.Equal($"Bearer {CopilotStudioToken}", Assert.Single(recorder.Authorizations));
        }

        [Theory]
        [InlineData("https://attacker.example/api/botmanagement/v1/environments/environment-id/bots")]
        [InlineData("https://contoso.crm.dynamics.com/api/botmanagement/v1/environments/environment-id/bots")]
        public async Task AuthorizeCopilotStudioRequestHandler_UntrustedDestination_IsSentNothing(string destination)
        {
            var recorder = new RecordingHandler();
            using var invoker = new HttpMessageInvoker(CreateHandler(recorder));

            await Assert.ThrowsAsync<UntrustedEndpointException>(() => invoker.SendAsync(new HttpRequestMessage(HttpMethod.Post, destination), CancellationToken.None));

            Assert.Empty(recorder.Authorizations);
        }

        private static TokenManager CreateTokenManager()
        {
            var tokenManager = new TokenManager();
            tokenManager.SetTokens(DataverseToken, CopilotStudioToken);
            return tokenManager;
        }

        private static AuthorizeCopilotStudioRequestHandler CreateHandler(HttpMessageHandler innerHandler) => new(CreateTokenManager()) { InnerHandler = innerHandler };

        private sealed class RecordingHandler : HttpMessageHandler
        {
            public List<string?> Authorizations { get; } = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Authorizations.Add(request.Headers.Authorization?.ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
        }
    }
}

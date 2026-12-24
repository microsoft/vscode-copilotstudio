namespace Microsoft.PowerPlatformLS.Impl.PullAgent.Auth
{
    using Microsoft.CopilotStudio.Sync;
    using System;
    using System.Net.Http.Headers;
    using System.Threading.Tasks;

    internal sealed class AuthorizeCopilotStudioRequestHandler : DelegatingHandler
    {
        private readonly ITokenProvider _tokenProvider;

        public AuthorizeCopilotStudioRequestHandler(ITokenProvider tokenProvider)
        {
            _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SyncEndpointTrust.RequireTrustedAgentManagementEndpoint(request.RequestUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokenProvider.GetCopilotStudioToken());
            return await base.SendAsync(request, cancellationToken);
        }
    }
}

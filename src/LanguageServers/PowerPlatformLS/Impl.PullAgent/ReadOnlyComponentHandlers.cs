namespace Microsoft.PowerPlatformLS.Impl.PullAgent
{
    using Microsoft.CommonLanguageServerProtocol.Framework;
    using Microsoft.CopilotStudio.Sync;
    using Microsoft.CopilotStudio.Sync.Dataverse;
    using Microsoft.PowerPlatformLS.Contracts.FileLayout;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Common;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models;
    using Microsoft.PowerPlatformLS.Contracts.Lsp.Models;
    using Microsoft.PowerPlatformLS.Impl.PullAgent.Auth;
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    internal class ListReadOnlyComponentsRequest : IHasWorkspace
    {
        public required Uri WorkspaceUri { get; set; }

        public ReadOnlyComponentsConnection? Connection { get; set; }
    }

    internal sealed class ReadOnlyComponentsConnection : DataverseRequest
    {
    }

    internal class ListReadOnlyComponentsResponse : ResponseBase
    {
        public IReadOnlyList<ReadOnlyComponentInfo> Components { get; set; } = Array.Empty<ReadOnlyComponentInfo>();
    }

    internal class GetReadOnlyComponentRequest : IHasWorkspace
    {
        public required Uri WorkspaceUri { get; set; }

        public required string ComponentId { get; set; }
    }

    [LanguageServerEndpoint("powerplatformls/listReadOnlyComponents", LanguageServerConstants.DefaultLanguageName)]
    internal class ListReadOnlyComponentsHandler : IRequestHandler<ListReadOnlyComponentsRequest, ListReadOnlyComponentsResponse, RequestContext>
    {
        private readonly IReadOnlyComponentReader _readOnlyComponentReader;
        private readonly IIslandControlPlaneService _islandControlPlaneService;
        private readonly IWorkspaceSynchronizer _synchronizer;
        private readonly ITokenManager _dataverseTokenManager;
        private readonly ISyncDataverseClient _dataverseClient;
        private readonly LspDataverseHttpClientAccessor _dataverseHttpClientAccessor;
        private readonly ILspLogger _logger;

        public ListReadOnlyComponentsHandler(IReadOnlyComponentReader readOnlyComponentReader, IIslandControlPlaneService islandControlPlaneService, IWorkspaceSynchronizer synchronizer, ITokenManager dataverseTokenManager, ISyncDataverseClient dataverseClient, LspDataverseHttpClientAccessor dataverseHttpClientAccessor, ILspLogger logger)
        {
            _readOnlyComponentReader = readOnlyComponentReader ?? throw new ArgumentNullException(nameof(readOnlyComponentReader));
            _islandControlPlaneService = islandControlPlaneService ?? throw new ArgumentNullException(nameof(islandControlPlaneService));
            _synchronizer = synchronizer ?? throw new ArgumentNullException(nameof(synchronizer));
            _dataverseTokenManager = dataverseTokenManager ?? throw new ArgumentNullException(nameof(dataverseTokenManager));
            _dataverseClient = dataverseClient ?? throw new ArgumentNullException(nameof(dataverseClient));
            _dataverseHttpClientAccessor = dataverseHttpClientAccessor ?? throw new ArgumentNullException(nameof(dataverseHttpClientAccessor));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public bool MutatesSolutionState => false;

        public async Task<ListReadOnlyComponentsResponse> HandleRequestAsync(ListReadOnlyComponentsRequest request, RequestContext context, CancellationToken cancellationToken)
        {
            try
            {
                var workspace = (IMcsWorkspace)context.Workspace;
                if (request.Connection is { } connection)
                {
                    await ConnectionHelper.ApplyConnectionContext(_islandControlPlaneService, _dataverseTokenManager, _dataverseHttpClientAccessor, _dataverseClient, connection, _synchronizer, workspace);
                }

                return new ListReadOnlyComponentsResponse { Code = 200, Components = await _readOnlyComponentReader.ListReadOnlyComponentsAsync(workspace.FolderPath, request.Connection is null ? null : _dataverseClient, cancellationToken) };
            }
            catch (Exception exception)
            {
                var (code, message) = LspExceptionHandler.Handle(exception, _logger, cancellationToken);
                return new ListReadOnlyComponentsResponse { Code = code, Message = message };
            }
        }
    }

    [LanguageServerEndpoint("powerplatformls/getReadOnlyComponent", LanguageServerConstants.DefaultLanguageName)]
    internal class GetReadOnlyComponentHandler : IRequestHandler<GetReadOnlyComponentRequest, GetFileResponse, RequestContext>
    {
        private readonly IReadOnlyComponentReader _readOnlyComponentReader;
        private readonly ILspLogger _logger;

        public GetReadOnlyComponentHandler(IReadOnlyComponentReader readOnlyComponentReader, ILspLogger logger)
        {
            _readOnlyComponentReader = readOnlyComponentReader ?? throw new ArgumentNullException(nameof(readOnlyComponentReader));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public bool MutatesSolutionState => false;

        public Task<GetFileResponse> HandleRequestAsync(GetReadOnlyComponentRequest request, RequestContext context, CancellationToken cancellationToken)
        {
            try
            {
                return Task.FromResult(_readOnlyComponentReader.GetCloudComponentContent(context.Workspace.FolderPath, request.ComponentId) is { } content ? new GetFileResponse { Code = 200, Content = content } : new GetFileResponse { Code = 404, Message = "This component is no longer in the agent. Run Get changes to refresh it." });
            }
            catch (Exception exception)
            {
                var (code, message) = LspExceptionHandler.Handle(exception, _logger, cancellationToken);
                return Task.FromResult(new GetFileResponse { Code = code, Message = message });
            }
        }
    }
}

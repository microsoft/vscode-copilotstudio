namespace Microsoft.PowerPlatformLS.Impl.PullAgent
{
    using Microsoft.Agents.Platform.Content;
    using Microsoft.CopilotStudio.Sync;

    internal abstract class DataverseRequest
    {
        public required EnvironmentInfo EnvironmentInfo { get; set; }

        public required SolutionInfo SolutionVersions { get; set; }

        public required AccountInfo AccountInfo { get; set; }

        public required string DataverseAccessToken { get; set; }

        public required string CopilotStudioAccessToken { get; set; }

        /// <summary>Builds the workspace sync binding this request describes for the agent or component collection it holds.</summary>
        public AgentSyncInfo BuildSyncInfo(Guid? agentId, Guid? componentCollectionId = null) => new AgentSyncInfo
        {
            AgentId = agentId,
            ComponentCollectionId = componentCollectionId,
            DataverseEndpoint = new Uri(EnvironmentInfo.DataverseUrl),
            EnvironmentId = EnvironmentInfo.EnvironmentId,
            EnvironmentDisplayName = EnvironmentInfo.DisplayName,
            SolutionVersions = SolutionVersions,
            AccountInfo = AccountInfo,
            AgentManagementEndpoint = SyncEndpointTrust.AbsoluteUriOf(EnvironmentInfo.AgentManagementUrl),
        };
    }
}

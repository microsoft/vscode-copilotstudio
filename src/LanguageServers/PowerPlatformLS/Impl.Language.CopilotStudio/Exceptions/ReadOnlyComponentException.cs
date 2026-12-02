namespace Microsoft.PowerPlatformLS.Impl.Language.CopilotStudio.Exceptions
{
    using Microsoft.CopilotStudio.McsCore;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models.Lsp;
    using Microsoft.PowerPlatformLS.Contracts.Lsp.Models;

    internal sealed class ReadOnlyComponentException : McsException
    {
        public ReadOnlyComponentException() : base(CacheOnlyComponents.DescribeReadOnlyFile("This file"), DiagnosticSeverity.Warning)
        {
        }

        protected override DiagnosticData GetDiagnosticData(LspDocument document, RequestContext context) => new DiagnosticData();
    }
}

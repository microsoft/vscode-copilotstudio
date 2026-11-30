namespace Microsoft.PowerPlatformLS.Impl.Language.CopilotStudio.Models
{
    using Microsoft.Agents.ObjectModel;
    using Microsoft.Agents.ObjectModel.Syntax;
    using Microsoft.CopilotStudio.McsCore;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Common;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models.Lsp;
    using Microsoft.PowerPlatformLS.Contracts.Lsp.Models;
    using Microsoft.PowerPlatformLS.Impl.Language.CopilotStudio.Completion;
    using Microsoft.PowerPlatformLS.Impl.Language.CopilotStudio.Exceptions;
    using Microsoft.PowerPlatformLS.Impl.Language.CopilotStudio.Validation;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Collections.Immutable;
    using System.Diagnostics;
    using System.Diagnostics.CodeAnalysis;
    using System.Linq;

    /// <summary>
    /// MCS Bot Definition wrapper.
    /// This is combining the equivalent of a Roslyn "Compilation" and "SemanticModel".
    /// It contains all the documents in the workspace and their semantic model and their syntax tree.
    /// It also contains the BotDefinition and its components, extracted and parsed from the documents, then combined together.
    /// MCS files are not technically compiled in the traditional sense.
    /// </summary>
    internal class McsCompilationAnalyzer
    {
        private readonly IReadOnlyDictionary<LspDocument, IEnumerable<Exception>> _workspaceErrors;
        private readonly IReadOnlyDictionary<FilePath, LspDocument> _documents;
        private readonly DefinitionBase _root;
        private readonly Lazy<DefinitionBase?> _cloudCache;
        private readonly ConcurrentDictionary<string, ImmutableArray<IUnknown>> _cloudUnknownElementsBySchemaName = new(StringComparer.Ordinal);

        public McsCompilationAnalyzer(
            IReadOnlyDictionary<FilePath, LspDocument> documents,
            DefinitionBase root,
            IReadOnlyDictionary<LspDocument, IEnumerable<Exception>> workspaceErrors)
        {
            _documents = documents;
            _root = root;
            _workspaceErrors = workspaceErrors;
            _cloudCache = new Lazy<DefinitionBase?>(() => McsWorkspaceCompiler.ReadCloudCache(documents));
        }

        private const string UncompiledDocumentMessage = "Document was not compiled under the current Agent Definition.";

        public DefinitionBase RootDefinition => _root;

        /// <summary>
        /// Gets diagnostics for a given <see cref="McsLspDocument"/> in the current compilation context.
        /// Returns an empty list if the document is a <see cref="DefinitionBase"/> or an icon.
        /// If the document root cannot be determined, returns an informational diagnostic unless the file model is a <see cref="SourceFileElement"/>.
        /// Otherwise, collects diagnostics from the bot element tree and workspace errors.
        /// </summary>
        /// <param name="document">The <see cref="McsLspDocument"/> to analyze.</param>
        /// <param name="context">The request context for diagnostic conversion.</param>
        /// <returns>An enumerable of <see cref="Diagnostic"/> objects for the document.</returns>
        /// <remarks>
        /// Currently, when retrieving all workspace diagnostics, the method is called for each document, leading to repeated traversals of the bot element tree.
        /// Potential optimization would return all diagnostics for the entire workspace at once, instead of per document.
        /// </remarks>
        /// <code>
        /// IEnumerable{BotElement} omDiagnostics = _root.DescendantsAndSelf().Where(x => x.Diagnostics.Any());
        /// var docsDiagnostics = omDiagnostics.Select(x =>
        /// {
        /// var elementWithSyntax = x.DescendantsAndSelf(x => x is BotComponentBase).FirstOrDefault(x => x.Syntax != null);
        /// var parentDocument = FindParentDocument(elementWithSyntax);
        /// return (parentDocument, FormatDiagnostics(x, elementWithSyntax));
        /// });
        /// var workspaceDiagnostics = _workspaceErrors.Select(docToErrors => (docToErrors.Key, docToErrors.Value.Select(error => ConvertErrorToDiagnostic(docToErrors.Key, error, context))));
        /// return docsDiagnostics
        /// .Concat(workspaceDiagnostics)
        /// .GroupBy(x => x.Item1)
        /// .ToDictionary(g => g.Key,  g => g.SelectMany(x => x.Item2));
        /// </code>
        internal IEnumerable<Diagnostic> GetDiagnostics(McsLspDocument document, RequestContext context)
        {
            if (document.FileModel is DefinitionBase ||
                document.IsIcon)
            {
                return [];
            }

            IEnumerable<Diagnostic> diagnostics;
            if (IsReadOnlyDocument(document))
            {
                diagnostics = [];
            }
            else if (!TryGetDocumentRoot(document, out var currentFileRootElement))
            {
                if (document.FileModel is SourceFileElement)
                {
                    // ideally, this should be rooted in the definition base.
                    diagnostics = [];
                }
                else
                {
                    diagnostics = [
                        new Diagnostic
                        {
                            Message = UncompiledDocumentMessage,
                            Severity = DiagnosticSeverity.Information,
                            Range = Range.Zero,
                        }
                    ];
                }
            }
            else
            {
                if (currentFileRootElement is BotEntity)
                {
                    IEnumerable<BotElement> omDiagnostics = currentFileRootElement.DescendantsAndSelf().Where(x => x.Diagnostics.Any() && x.Syntax?.SourceUri == document.Uri);
                    diagnostics = omDiagnostics.SelectMany(x => FormatDiagnostics(x));
                }
                else
                {
                    // attach Diagnostics of BotComponents to their child's element
                    var diagnosticsRoot = currentFileRootElement.ParentOfType<BotComponentBase>() ?? currentFileRootElement;
                    IEnumerable<BotElement> omDiagnostics = diagnosticsRoot.DescendantsAndSelf().Where(x => x.Diagnostics.Any());
                    diagnostics = omDiagnostics.SelectMany(x => FormatDiagnostics(x, currentFileRootElement));
                }
            }

            if (_workspaceErrors.TryGetValue(document, out var errors))
            {
                diagnostics = diagnostics.Concat(errors.Select(error => ConvertErrorToDiagnostic(document, error, context)));
            }

            return diagnostics;
        }

        private Diagnostic ConvertErrorToDiagnostic(LspDocument currentDocument, Exception error, RequestContext context)
        {
            var mcsDiagnostic = (error as McsException)?.GetDiagnostic(currentDocument, context);
            return mcsDiagnostic ?? new Diagnostic
            {
                Range = Range.Zero,
                Message = error.Message,
                Severity = DiagnosticSeverity.Error,
            };
        }

        private LspDocument FindParentDocument(BotElement? botElement)
        {
            if (botElement?.Syntax != null)
            {
                return _documents[botElement.Syntax.SourceUri.ToFilePath()];
            }

            throw new Exception($"Unable to find parent document for {botElement}.");
        }

        private IEnumerable<Diagnostic> FormatDiagnostics(BotElement botElement, BotElement? knownParent = null)
        {
            var parentDocument = FindParentDocument(knownParent ?? botElement);
            var agentRootUri = GetAgentRootUri(parentDocument);
            var isUnchangedCloudElement = IsUnchangedCloudElement(botElement);
            foreach (var diagnostic in botElement.Diagnostics)
            {
                foreach (var lspDiagnostic in diagnostic.ToLspDiagnostics(botElement, parentDocument.MarkResolver, agentRootUri, isUnchangedCloudElement))
                {
                    yield return lspDiagnostic;
                }
            }
        }

        private bool IsUnchangedCloudElement(BotElement element) => element is IUnknown unknownElement && element.ParentOfType<BotComponentBase>()?.SchemaNameString is { Length: > 0 } schemaName && _cloudUnknownElementsBySchemaName.GetOrAdd(schemaName, GetCloudUnknownElements).Any(cloudElement => Equals(cloudElement.RawData, unknownElement.RawData));

        private ImmutableArray<IUnknown> GetCloudUnknownElements(string schemaName) => _cloudCache.Value?.TryGetComponentBySchemaName(schemaName, out var cloudComponent) == true && cloudComponent.RootElement is { } cloudRoot ? cloudRoot.DescendantsAndSelf().OfType<IUnknown>().ToImmutableArray() : ImmutableArray<IUnknown>.Empty;

        private static System.Uri? GetAgentRootUri(LspDocument document)
        {
            if (document is not McsLspDocument mcsDocument)
            {
                return null;
            }

            var fileUri = mcsDocument.Uri.ToString();
            var relativePath = mcsDocument.RelativePath.ToString().Replace('\\', '/');
            if (relativePath.Length == 0 || !fileUri.EndsWith(relativePath, System.StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return new System.Uri(fileUri.Substring(0, fileUri.Length - relativePath.Length));
        }

        /// <summary>Resolves the document root, returning false when the file failed to parse and has no model.</summary>
        public bool TryGetDocumentRoot(McsLspDocument document, [NotNullWhen(true)] out BotElement? root)
        {
            try
            {
                root = GetDocumentRoot(document);
                return root != null;
            }
            catch (InvalidOperationException)
            {
                root = null;
                return false;
            }
        }

        public bool TryGetUncompiledDocumentFailure(McsLspDocument document, [NotNullWhen(true)] out Exception? failure)
        {
            if (document.FileModel is SourceFileElement || TryGetDocumentRoot(document, out _) || IsReadOnlyDocument(document))
            {
                failure = null;
                return false;
            }

            failure = _workspaceErrors.TryGetValue(document, out var errors)
                ? errors.FirstOrDefault(error => error is not AgentFileMissingException)
                : null;
            failure ??= new InvalidOperationException(UncompiledDocumentMessage);
            return true;
        }

        private bool IsReadOnlyDocument(LspDocument document) => _workspaceErrors.TryGetValue(document, out var errors) && errors.Any(error => error is ReadOnlyComponentException);

        /// <summary>
        /// Returns a BotElement that properly wrapped under a <see cref="RootDefinition"/>.
        /// This is essential for symbol operations to succeed.
        /// </summary>
        /// <param name="document"></param>
        /// <returns></returns>
        public BotElement GetDocumentRoot(McsLspDocument document)
        {
            var currentFileRootElement = document.FileModel;
            BotElement wrappedNode;

            if (currentFileRootElement == null)
            {
                throw new InvalidOperationException($"FileModel is missing");
            }

            var uri = currentFileRootElement?.Syntax?.SourceUri;

            if (currentFileRootElement is SourceFileElement || currentFileRootElement is FileAttachmentComponent)
            {
                // Not yet rooted in BotDefinition. 
                return currentFileRootElement; 
            }

            if (currentFileRootElement is DefinitionBase)
            {
                wrappedNode = _root;
            }
            else
            {
                Debug.Assert(uri != null);
                wrappedNode = _root.FindElementBySyntaxUri(uri);
            }
            return wrappedNode;
        }
    }
}

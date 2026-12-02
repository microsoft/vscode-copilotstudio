namespace Microsoft.PowerPlatformLS.Impl.Language.CopilotStudio.Models
{
    using Microsoft.Agents.ObjectModel;
    using Microsoft.Agents.ObjectModel.Abstractions;
    using Microsoft.Agents.ObjectModel.FileProjection;
    using Microsoft.Agents.ObjectModel.PowerFx;
    using Microsoft.CommonLanguageServerProtocol.Framework;
    using Microsoft.CopilotStudio.McsCore;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models;
    using Microsoft.PowerPlatformLS.Contracts.Internal.Models.Lsp;
    using Microsoft.PowerPlatformLS.Impl.Language.CopilotStudio.Exceptions;
    using Microsoft.PowerPlatformLS.Impl.Language.CopilotStudio.Utilities;
    using System;
    using System.Collections.Generic;

    internal class McsWorkspaceCompiler : IWorkspaceCompiler<DefinitionBase>
    {
        private readonly PowerFxExpressionChecker _expressionChecker;
        private readonly IClientInformation _clientInfo;
        private readonly Contracts.FileLayout.IMcsFileParser _fileParser;
        private readonly IAgentFilesAnalyzer _fileReader;
        private readonly IFeatureConfiguration _featureConfiguration;
        private readonly ILspLogger _logger;
        private readonly IReferenceResolver _referenceResolver;
        private readonly IFileAccessorFactory _fileAccessorFactory;
        private readonly IComponentPathResolver _componentPathResolver;

        public McsWorkspaceCompiler(ILspLogger logger, IFeatureConfiguration featureConfiguration, IClientInformation clientInfo, Contracts.FileLayout.IMcsFileParser fileParser, IAgentFilesAnalyzer fileReader, IReferenceResolver referenceResolver, IFileAccessorFactory fileAccessorFactory, IComponentPathResolver componentPathResolver)
        {
            _logger = logger;
            _featureConfiguration = featureConfiguration;
            _expressionChecker = new(featureConfiguration);
            _clientInfo = clientInfo;
            _fileParser = fileParser;
            _fileReader = fileReader;
            _referenceResolver = referenceResolver;
            _fileAccessorFactory = fileAccessorFactory;
            _componentPathResolver = componentPathResolver;
        }

        public Compilation<DefinitionBase> Compile(IReadOnlyDictionary<FilePath, LspDocument> documents, DirectoryPath workspacePath, bool isFull = false)
        {
            var errors = new Dictionary<LspDocument, IEnumerable<Exception>>();
            var (bot, validateAcrossComponents) = CompileDefinition(documents, workspacePath, errors); 
            
            try
            {
                bot = bot.ValidateFromMcsWorkspace(validateAcrossComponents, _expressionChecker, _featureConfiguration);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Validation from MCS workspace failed: {ex.Message}.");
            }

            return new(bot, errors);
        }

        // workspacePath is needed to resolve relative references. 
        private (DefinitionBase, bool) CompileDefinition(IReadOnlyDictionary<FilePath, LspDocument> documents, DirectoryPath workspacePath, Dictionary<LspDocument, IEnumerable<Exception>> errors)
        {
            var components = new List<BotComponentBase>();
            var environmentVariables = new List<EnvironmentVariableDefinition>();

            var baseDefinition = ReadCloudCache(documents);
            var settings = FirstOrDefaultDocumentOfType<BotEntity>();
            var componentCollection = FirstOrDefaultDocumentOfType<BotComponentCollection>();

            (var referencesDoc, var references) = FirstOrDefaultLspDocumentOfType<ReferencesSourceFile>();
            (var connectionReferencesDoc, var connectionReferencesFile) = FirstOrDefaultLspDocumentOfType<ConnectionReferencesSourceFile>();

            // BotEntitySchemaName? schemaPrefix;
            ProjectionContext projectionContext;
            if (settings != null)
            {
                projectionContext = new ProjectionContext(BotName: settings.SchemaName.Value);
            }
            else if (componentCollection != null)
            {
                projectionContext = new ProjectionContext(BotName: componentCollection.SchemaName.Value);
            } else
            {
                projectionContext = new ProjectionContext();
            }

            // The authoring shape selects the projection rule set (TDD D31, parallels the
            // sync-side D20). CLI agents store the entity in settings.mcs.yml with a typed
            // AgentSettings block; threading CliCopilot lets the three-layer .mcs.yml
            // components (behaviors/, capabilities/tools/, capabilities/knowledge/) resolve
            // to their CLI schema names instead of being mis-schema'd via the classic path.
            // (.sync.yaml overlays route to generic YAML and never reach this MCS compiler.)
            var authoringShape = settings != null
                ? AgentClassifier.DetectAuthoringShape(settings)
                : AuthoringShape.Classic;

            bool hasAgentFile = componentCollection != null;
            string? iconBase64 = null;
            var fileAccessor = _fileAccessorFactory.Create(workspacePath);
            var childAgentSchemaLinks = ChildAgentLink.ReadSchemaLinks(fileAccessor);
            var skillIdentityDefinition = baseDefinition as BotDefinition ?? new BotDefinition();
            if (settings != null)
            {
                skillIdentityDefinition = skillIdentityDefinition.WithEntity(settings);
            }
            var skillSchemaLinks = SkillLink.ReadSchemaLinks(fileAccessor, skillIdentityDefinition);
            var cachedComponentsByPath = BuildCachedComponentsByPath(baseDefinition);
            var hasUnreadableCloudComponents = baseDefinition?.Components.Any(component => !CacheOnlyComponents.HasFileProjection(component)) == true;

            foreach (var document in documents.Values)  
            {
                var mcsDocument = document.As<McsLspDocument>();

                if (mcsDocument.IsIcon)
                {
                    iconBase64 = mcsDocument.Text;
                    continue;
                }

                if (mcsDocument.FileModel is EnvironmentVariableDefinition environmentVariableDefinition)
                {
                    environmentVariables.Add(environmentVariableDefinition);
                    continue;
                }

                var childAgentSchemaOverride = childAgentSchemaLinks.Count > 0
                    && mcsDocument.FileModel is AgentDialog
                    && mcsDocument.RelativePath.TryGetSubAgentName(out var childAgentFolderName, out _)
                    && childAgentSchemaLinks.TryGetValue(childAgentFolderName, out var linkedSchemaName)
                    ? linkedSchemaName
                    : null;

                var skillSchemaOverride = skillSchemaLinks.Count > 0
                    && mcsDocument.FileModel is InlineAgentSkill
                    && SkillLink.TryGetSkillName(mcsDocument.RelativePath, out var skillName)
                    && skillSchemaLinks.TryGetValue(skillName, out var linkedSkillSchema)
                    ? linkedSkillSchema
                    : null;

                var authoredSchemaOverride = McsFileParserCore.ReadMcsMetadata(mcsDocument.FileModel).SchemaName;

                var cachedComponentOverride = cachedComponentsByPath.TryGetValue(mcsDocument.RelativePath.ToString(), out var cachedComponent) ? cachedComponent : null;

                if (hasUnreadableCloudComponents && baseDefinition != null && mcsDocument.FileModel is IUnknownBotElement and BotElement unknownFileModel && CacheOnlyComponents.HasUnreadableCloudCopy(unknownFileModel, mcsDocument.RelativePath, baseDefinition, _componentPathResolver, projectionContext.BotName, authoringShape))
                {
                    AddErrorForDocument(errors, document, new ReadOnlyComponentException());
                    continue;
                }

                var (component, error) = _fileParser.CompileFile(mcsDocument, projectionContext, authoringShape, childAgentSchemaOverride ?? skillSchemaOverride ?? authoredSchemaOverride ?? cachedComponentOverride?.SchemaNameString);

                if (component != null)
                {
                    if (hasUnreadableCloudComponents && baseDefinition != null && CacheOnlyComponents.HasUnreadableCloudCopy(component, baseDefinition))
                    {
                        AddErrorForDocument(errors, document, new ReadOnlyComponentException());
                    }

                    if (cachedComponentOverride != null)
                    {
                        var (fileDisplayName, fileDescription) = McsFileParserCore.TryGetMcsMetadata(mcsDocument.FileModel);
                        if (fileDisplayName == null || fileDescription == null)
                        {
                            var builder = component.ToBuilder();
                            builder.DisplayName = fileDisplayName ?? cachedComponentOverride.DisplayName;
                            builder.Description = fileDescription ?? cachedComponentOverride.Description;
                            component = builder.Build();
                        }
                    }

                    components.Add(component);
                }

                if (error != null)
                {
                    AddErrorForDocument(errors, document, error);
                }

                if (mcsDocument.FileModel is GptComponentMetadata)
                {
                    hasAgentFile = true;
                }
            }

            if (!hasAgentFile && documents.Any())
            {
                var isCliAgent = authoringShape == AuthoringShape.CliCopilot;
                if (!isCliAgent && !HasUnreadableDocument(documents))
                {
                    AddErrorForDocument(errors, documents.First().Value, new AgentFileMissingException(_clientInfo));
                }
            }

            bool validateAcrossComponents = false;
            DefinitionBase result;
            if (componentCollection != null)
            {
                validateAcrossComponents = true;
                var baseCollectionDefinition = baseDefinition as BotComponentCollectionDefinition ?? new BotComponentCollectionDefinition();
                // merge collection.mcs.yml content with the additional properties in the snapshot while preserving syntax
                var collection = baseCollectionDefinition.ComponentCollection?.ApplyYamlFileProperties(componentCollection) ?? componentCollection;
                result = baseCollectionDefinition.WithComponentCollection(collection);
            }
            else
            {
                validateAcrossComponents = settings != null || hasAgentFile;
                var baseAgentDefinition = baseDefinition as BotDefinition ?? new BotDefinition();
                // merge settings.mcs.yml content with the additional properties in the snapshot while preserving syntax
                var entity = baseAgentDefinition.Entity?.ApplySettingsYamlProperties(settings) ?? settings;

                if (iconBase64 != null && entity != null)
                {
                    var entityWithIcon = entity.WithIconBase64(iconBase64);
                    entity = BotElementRewriterWithSyntaxDataPreservation.WithOriginalSyntaxData(entity, entityWithIcon) as BotEntity;
                }
                else if (entity != null && !fileAccessor.Exists(new AgentFilePath("icon.png")))
                {
                    var entityWithoutIcon = entity.WithIconBase64(null);
                    entity = BotElementRewriterWithSyntaxDataPreservation.WithOriginalSyntaxData(entity, entityWithoutIcon) as BotEntity;
                }

                result = baseAgentDefinition.WithEntity(entity);

                if (references != null)
                {
                    var componentCollections = new List<BotComponentCollection>();

                    foreach (var item in references.ComponentCollections)
                    {
                        try
                        {
                            var cc = _referenceResolver.ResolveComponentCollectionOrThrow(workspacePath, item);
                            {
                                if (cc.ComponentCollection != null)
                                {
                                    componentCollections.Add(cc.ComponentCollection);

                                    // CCs are compile-time concepts. we must copy the components out.
                                    components.AddRange(cc.Components);
                                }
                            }
                        }
                        catch (McsException ex)
                        {
                            // Missing reference. This could happen if we didn't sync it.
                            // Or it the user just edited the file directly.
                            if (referencesDoc != null)
                            {
                                AddErrorForDocument(errors, referencesDoc, ex);
                            }
                        }
                    }

                    result = ((BotDefinition)result).WithComponentCollections(componentCollections);
                }                
            }

            var workspaceEnvironmentVariables = result.EnvironmentVariables
                                                    .Concat(environmentVariables)
                                                    .Where(ev => ev.SchemaName.Value != null)
                                                    .GroupBy(ev => ev.SchemaName.Value, StringComparer.OrdinalIgnoreCase)
                                                    .Select(g => g.Last());

            result = result.WithEnvironmentVariables(workspaceEnvironmentVariables);

            var workspaceSchemaNames = components
                .Select(component => component.SchemaNameString)
                .OfType<string>()
                .Where(schemaName => schemaName.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            var componentsNotInWorkspace = result.Components.Where(component => component.SchemaNameString is not { Length: > 0 } schemaName || !workspaceSchemaNames.Contains(schemaName)).ToList();
            var readOnlyComponentRecord = componentsNotInWorkspace.Any(component => !CacheOnlyComponents.IsCacheOnly(component)) ? ReadOnlyComponentRecord.Read(fileAccessor) : null;
            var workspaceComponents = componentsNotInWorkspace.Where(component => CacheOnlyComponents.IsCacheOnly(component) || readOnlyComponentRecord?.Protects(component) == true).Concat(components);
            result = result.WithComponents(workspaceComponents);
            
            // Merge connection references from connectionreferences.mcs.yml file
            if (connectionReferencesFile != null && connectionReferencesFile.ConnectionReferences.Any())
            {
                var existingRefs = result.ConnectionReferences.ToList();
                var fileRefs = connectionReferencesFile.ConnectionReferences;
                
                // Merge file references with existing ones, preferring file content
                var mergedRefs = fileRefs
                    .Select(fileRef =>
                    {
                        if (!string.IsNullOrEmpty(fileRef.ConnectionId?.ToString()))
                        {
                            return fileRef;
                        }

                        var cachedRef = existingRefs.FirstOrDefault(existingRef => existingRef.ConnectionReferenceLogicalName.Equals(fileRef.ConnectionReferenceLogicalName));
                        var cachedConnectionId = cachedRef?.ConnectionId?.ToString();

                        return string.IsNullOrEmpty(cachedConnectionId) ? fileRef : fileRef.WithConnectionId(cachedConnectionId);
                    })
                    .Concat(existingRefs.Where(existingRef =>
                        !fileRefs.Any(fileRef => fileRef.ConnectionReferenceLogicalName.Equals(existingRef.ConnectionReferenceLogicalName))));

                result = result.WithConnectionReferences(mergedRefs);
            }
            
            var knownAiModelIds = result.AIModelDefinitions.Where(definition => definition.Id.HasValue).Select(definition => definition.Id.Value).ToHashSet();
            var localAiModelDefinitions = _fileReader.ReadNewLocalAiModelDefinitions(workspacePath, knownAiModelIds);
            if (!localAiModelDefinitions.IsDefaultOrEmpty)
            {
                result = result.WithAIModelDefinitions(result.AIModelDefinitions.AddRange(localAiModelDefinitions));
            }

            return (result, validateAcrossComponents);

            IReadOnlyDictionary<string, BotComponentBase> BuildCachedComponentsByPath(DefinitionBase? definition)
            {
                if (definition == null)
                {
                    return new Dictionary<string, BotComponentBase>(StringComparer.OrdinalIgnoreCase);
                }

                var cacheBotDefinition = definition as BotDefinition;
                var cacheShape = cacheBotDefinition == null ? (AuthoringShape?)null : AgentClassifier.DetectAuthoringShape(cacheBotDefinition.Entity);
                var componentsByPath = new Dictionary<string, List<BotComponentBase>>(StringComparer.OrdinalIgnoreCase);

                foreach (var component in definition.Components.Where(CacheOnlyComponents.HasFileProjection))
                {
                    if (string.IsNullOrEmpty(component.SchemaNameString))
                    {
                        continue;
                    }

                    string path;
                    try
                    {
                        path = cacheShape.HasValue ? _componentPathResolver.GetComponentPath(component, definition, cacheShape.Value) : _componentPathResolver.GetComponentPath(component, definition);
                    }
                    catch (InvalidOperationException)
                    {
                        continue;
                    }

                    if (!componentsByPath.TryGetValue(path, out var matchingComponents))
                    {
                        matchingComponents = new List<BotComponentBase>();
                        componentsByPath[path] = matchingComponents;
                    }

                    matchingComponents.Add(component);
                }

                return componentsByPath
                    .Where(entry => entry.Value.Select(component => component.SchemaNameString).Distinct(StringComparer.Ordinal).Count() == 1)
                    .ToDictionary(entry => entry.Key, entry => entry.Value[0], StringComparer.OrdinalIgnoreCase);
            }

            T? FirstOrDefaultDocumentOfType<T>() where T : BotElement
            {
                return documents.Values.Select(document => document.As<McsLspDocument>().FileModel).OfType<T>().FirstOrDefault();
            }

            (McsLspDocument?, T?) FirstOrDefaultLspDocumentOfType<T>() where T : BotElement
            {
                foreach(var document in documents.Values.OfType<McsLspDocument>())
                {
                    if (document.FileModel is T fileModel)
                    {
                        return (document, fileModel);
                    }
                }
                return (null, null);
            }
        }

        internal static DefinitionBase? ReadCloudCache(IReadOnlyDictionary<FilePath, LspDocument> documents) => documents.Values.Select(document => document.As<McsLspDocument>().FileModel).OfType<DefinitionBase>().Select(CacheOnlyComponents.WithoutUnknownComponentKinds).FirstOrDefault();

        private static bool HasUnreadableDocument(IReadOnlyDictionary<FilePath, LspDocument> documents)
            => documents.Values.Any(document => document.As<McsLspDocument>() is { IsIcon: false, FileModel: null });

        private static void AddErrorForDocument(Dictionary<LspDocument, IEnumerable<Exception>> errors, LspDocument document, Exception error)
        {
            if (!errors.ContainsKey(document))
            {
                errors[document] = new List<Exception>();
            }
            ((List<Exception>)errors[document]).Add(error);
        }
    }
}

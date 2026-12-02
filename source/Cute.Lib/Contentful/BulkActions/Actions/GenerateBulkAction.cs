using Azure.AI.OpenAI;
using Contentful.Core.Extensions;
using Contentful.Core.Models;
using Contentful.Core.Search;
using Cute.Lib.AiModels;
using Cute.Lib.AzureOpenAi.Batch;
using Cute.Lib.Contentful.BulkActions.Models;
using Cute.Lib.Contentful.CommandModels.ContentGenerateCommand;
using Cute.Lib.Contentful.GraphQL;
using Cute.Lib.Exceptions;
using Cute.Lib.Extensions;
using Cute.Lib.Scriban;
using Cute.Lib.Serializers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenAI.Chat;
using Scriban;
using Scriban.Runtime;
using System.ClientModel;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Cute.Lib.Contentful.BulkActions.Actions;

public enum GenerateOperation
{
    GenerateSingle,
    GenerateParallel,
    GenerateBatch,
    ListBatches,
}

public class GenerationFailure
{
    public string EntryKey { get; init; } = string.Empty;
    public string EntryTitle { get; init; } = string.Empty;
    public string EntryId { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public string Stage { get; init; } = string.Empty; // "AI Generation" or "Contentful Update"
    public Exception? Exception { get; init; }
}

public class GenerateBulkAction(
        ContentfulConnection contentfulConnection,
        HttpClient httpClient,
        IAzureOpenAiOptionsProvider azureOpenAiOptionsProvider,
        IReadOnlyDictionary<string, string?> appSettings)
    : BulkActionBase(contentfulConnection, httpClient)

{
    private readonly IAzureOpenAiOptionsProvider _azureOpenAiOptionsProvider = azureOpenAiOptionsProvider;

    private readonly IReadOnlyDictionary<string, string?> _appSettings = appSettings;

    private Dictionary<string, ContentType>? _withContentTypes;

    private GenerateOperation _operation = GenerateOperation.GenerateBatch;

    private readonly List<GenerationFailure> _failures = new();

    private readonly ConcurrentDictionary<string, byte> _updatedEntryIds = new();

    /// <summary>Ids of the entries this run wrote to.</summary>
    public IReadOnlyCollection<string> UpdatedEntryIds => _updatedEntryIds.Keys.ToList();

    /// <summary>
    /// True for jobs that refresh values that already exist (the Google review snapshot). The
    /// publish step should then publish only the entries this run wrote, never an editor's
    /// unrelated draft.
    /// </summary>
    public bool PublishOnlyUpdatedEntries { get; private set; }

    public GenerateBulkAction WithContentTypes(IEnumerable<ContentType> contentTypes)
    {
        _withContentTypes = contentTypes.ToDictionary(ct => ct.SystemProperties.Id);
        return this;
    }

    public GenerateBulkAction WithGenerateOperation(GenerateOperation operation)
    {
        _operation = operation;
        return this;
    }

    public override IList<ActionProgressIndicator> ActionProgressIndicators() =>
        [
            new() { Intent = "Generating content..." },
    ];

    public override Task<IEnumerable<string>> ExecuteAsync(Action<BulkActionProgressEvent>[]? progressUpdaters = null)
    {
        // Need to be refactored
        throw new NotImplementedException();
    }

    public async Task GenerateContent(string metaPromptKey,
        DisplayActions displayActions,
        Action<int, int>? progressUpdater = null,
        bool testOnly = false,
        DataFilter? dataFilter = null,
        string[]? modelNames = null,
        string? searchKey = null)
    {
        var options = _azureOpenAiOptionsProvider.GetAzureOpenAIClientOptions();

        _httpClient.BaseAddress = new Uri(options.Endpoint);

        _httpClient.DefaultRequestHeaders.Add("api-key", options.ApiKey);

        displayActions.DisplayRuler?.Invoke();
        displayActions.DisplayBlankLine?.Invoke();
        displayActions.DisplayFormatted?.Invoke($"Reading prompt entry {metaPromptKey}...");
        displayActions.DisplayBlankLine?.Invoke();

        var cuteContentGenerateEntryLocalized = _contentfulConnection.GetPreviewEntryByKeyWithAllLocales<CuteContentGenerateLocalized>(metaPromptKey, "cuteContentGenerate")
            ?? throw new CliException($"No 'cuteContentGenerate' entry with key '{metaPromptKey}' found.");

        if (cuteContentGenerateEntryLocalized is null)
        {
            throw new CliException($"No 'cuteContentGenerate' entry with key '{metaPromptKey}' found.");
        }

        var defaultLocaleCode = (await _contentfulConnection.GetDefaultLocaleAsync()).Code;
        var locales = GetProcessedLocales(cuteContentGenerateEntryLocalized, displayActions)
            .OrderByDescending(k => k == defaultLocaleCode);

        if (_operation == GenerateOperation.ListBatches)
        {
            await ListBatches(cuteContentGenerateEntryLocalized.GetBasicEntry((await _contentfulConnection.GetDefaultLocaleAsync()).Code, (await _contentfulConnection.GetDefaultLocaleAsync()).Code), displayActions);
            return;
        }

        var isReviewJob = UsesGoogleReviews(cuteContentGenerateEntryLocalized.GetBasicEntry(defaultLocaleCode, defaultLocaleCode));

        if (isReviewJob)
        {
            PublishOnlyUpdatedEntries = true;
            PrepareGoogleReviewRun(cuteContentGenerateEntryLocalized.GetBasicEntry(defaultLocaleCode, defaultLocaleCode), displayActions);
        }

        foreach (var locale in locales)
        {
            var cuteContentGenerateEntry = cuteContentGenerateEntryLocalized.GetBasicEntry(locale, (await _contentfulConnection.GetDefaultLocaleAsync()).Code);
            displayActions.DisplayFormatted?.Invoke($"Executing query {cuteContentGenerateEntry.CuteDataQueryEntry.Key}...");
            displayActions.DisplayBlankLine?.Invoke();

            var queryResult = new JArray();
            var totalRead = 0;
            var reviewSkips = new List<string>();
            var reviewChecked = 0;
            await foreach (var entry in GetQueryData(cuteContentGenerateEntry, searchKey))
            {
                progressUpdater?.Invoke(queryResult.Count, ++totalRead);

                if (!testOnly && dataFilter is not null && !dataFilter.Compare(entry))
                {
                    continue;
                }

                // The review snapshot is refreshed on every run, so an existing value doesn't skip the
                // entry. Entries out of scope, or whose Uberall data is missing or incomplete, are left
                // as they are.
                if (isReviewJob)
                {
                    // Sorting centres fetches each one's reviews from Uberall (about 2 calls a second): show it moving.
                    // Its own count: totalRead only moves when there is a progress bar.
                    if (++reviewChecked % 250 == 0)
                    {
                        displayActions.DisplayDim?.Invoke($"Checked {reviewChecked} centres: {queryResult.Count} to evaluate, {reviewSkips.Count} left unchanged...");
                    }

                    var skipReason = CuteFunctions.GetGoogleReviewSkipReason(entry, DateTime.UtcNow);

                    if (skipReason is not null)
                    {
                        reviewSkips.Add(skipReason);
                        // In a changed-only run most centres have nothing new: count them, don't list them.
                        if (skipReason != CuteFunctions.ReviewNoRecentActivity)
                        {
                            displayActions.DisplayDim?.Invoke($"[{entry["key"]}] left unchanged: {skipReason}");
                        }
                        continue;
                    }
                }
                else if (!testOnly && await EntryHasExistingContentWithFallback(cuteContentGenerateEntry, entry, locale))
                {
                    continue;
                }

                queryResult.Add(entry);
            }

            if (reviewSkips.Count > 0)
            {
                displayActions.DisplayBlankLine?.Invoke();
                displayActions.DisplayFormatted?.Invoke($"Left unchanged: {reviewSkips.Count} entries...");
                foreach (var group in reviewSkips.GroupBy(SkipReasonGroup).OrderByDescending(g => g.Count()))
                {
                    displayActions.DisplayFormatted?.Invoke($"  {group.Count()} - {group.Key}");
                }
            }

            displayActions.DisplayFormatted?.Invoke($"Found {queryResult.Count} entries...");
            displayActions.DisplayBlankLine?.Invoke();

            displayActions.DisplayRuler?.Invoke();
            displayActions.DisplayBlankLine?.Invoke();

            progressUpdater?.Invoke(0, Math.Max(1, queryResult.Count));

            if(queryResult.Count == 0)
            {
                displayActions.DisplayFormatted?.Invoke($"No entries to process for locale '{locale}'...");
                displayActions.DisplayBlankLine?.Invoke();
                continue;
            }

            if (IsTemplateOnly(cuteContentGenerateEntry))
            {
                // No model: the rendered prompt is the value (e.g. a name built from other fields).
                await ProcessQueryResultsTemplateOnly(cuteContentGenerateEntry, queryResult, displayActions, progressUpdater, testOnly);
            }
            else if (modelNames == null || modelNames.Length == 0)
            {
                switch (_operation)
                {
                    case GenerateOperation.GenerateSingle:
                        await ProcessQueryResults(cuteContentGenerateEntry, queryResult, displayActions, progressUpdater, testOnly, cuteContentGenerateEntry.DeploymentModel);
                        break;

                    case GenerateOperation.GenerateParallel:
                        await ProcessQueryResultsInParallel(cuteContentGenerateEntry, queryResult, displayActions, progressUpdater, testOnly, cuteContentGenerateEntry.DeploymentModel);
                        break;

                    case GenerateOperation.GenerateBatch:
                        await ProcessQueryResultsInBatch(cuteContentGenerateEntry, queryResult, displayActions, progressUpdater, testOnly);
                        break;

                    default:
                        throw new NotImplementedException();
                }
            }
            else
            {
                await ProcessQueryResultsForModels(cuteContentGenerateEntry, queryResult, displayActions, progressUpdater, testOnly, modelNames);
            }
        }

        // Report any failures at the end
        ReportFailures(displayActions);
    }

    private async Task<CuteContentGenerateBatch?> GetOpenBatchEntry(CuteContentGenerate cuteContentGenerateEntry, JArray queryResult, DisplayActions displayActions, Action<int, int>? progressUpdater, bool testOnly)
    {
        var batchEntry = _contentfulConnection
            .GetAllPreviewEntries<CuteContentGenerateBatch>()
            .Where(cb => cb.CompletedAt is null && cb.CancelledAt is null && cb.ExpiredAt is null && cb.FailedAt is null)
            .Where(cb => cb.CuteContentGenerateEntry.Sys.Id == cuteContentGenerateEntry.Sys.Id)
            .SingleOrDefault();

        if (batchEntry == null) return null;

        if (cuteContentGenerateEntry is null) return null;

        displayActions.DisplayBlankLine?.Invoke();

        var azureOpenAiBatchProcessor = new AzureOpenAiBatchProcessor(_httpClient);

        displayActions.DisplayFormatted?.Invoke($"Getting batch status(es) from Azure Open AI at '{_httpClient.BaseAddress}'...");

        CreateBatchJobResponse? status;
        try
        {
            status = await azureOpenAiBatchProcessor.BatchJobStatus(batchEntry.Key);
            if (status == null)
            {
                throw new CliException("List batch status(es) from Azure Open AI failed.");
            }
        }
        catch (Exception ex)
        {
            var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
            
            // Add a general failure for the entire batch
            _failures.Add(new GenerationFailure
            {
                EntryKey = $"(batch {batchEntry.Key})",
                EntryTitle = $"(batch {batchEntry.Title})",
                EntryId = batchEntry.Key,
                ErrorMessage = errorMessage,
                Stage = "Azure OpenAI Batch Status Check",
                Exception = ex
            });
            
            displayActions.DisplayAlert?.Invoke($"❌ Azure OpenAI batch status check failed: {errorMessage}");
            displayActions.DisplayBlankLine?.Invoke();
            return batchEntry;
        }

        if (status.CompletedAt is not null)
        {
            batchEntry.CompletedAt = DateTimeExtensions.FromUnix(status.CompletedAt.Value);
            batchEntry.Status = status.Status;
            await SaveCuteBatchEntry(batchEntry, displayActions);

            try
            {
                await ProcessBatchResults(
                    azureOpenAiBatchProcessor.BatchJobResult(status.OutputFileId),
                    cuteContentGenerateEntry,
                    batchEntry,
                    queryResult, displayActions,
                    progressUpdater,
                    testOnly);

                batchEntry.Status = "completed-and-applied";
                batchEntry.AppliedAt = DateTime.UtcNow.StripMilliseconds();
                batchEntry.Sys.Version++;
                await SaveCuteBatchEntry(batchEntry, displayActions);
            }
            catch (Exception ex)
            {
                var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
                
                // Add a general failure for the batch result processing
                _failures.Add(new GenerationFailure
                {
                    EntryKey = $"(batch {batchEntry.Key})",
                    EntryTitle = $"(batch {batchEntry.Title})",
                    EntryId = batchEntry.Key,
                    ErrorMessage = errorMessage,
                    Stage = "Azure OpenAI Batch Result Processing",
                    Exception = ex
                });
                
                displayActions.DisplayAlert?.Invoke($"❌ Azure OpenAI batch result processing failed: {errorMessage}");
                displayActions.DisplayBlankLine?.Invoke();
            }
        }
        else if (status.ExpiredAt is not null)
        {
            batchEntry.ExpiredAt = DateTimeExtensions.FromUnix(status.ExpiredAt.Value);
            batchEntry.Status = status.Status;
            await SaveCuteBatchEntry(batchEntry, displayActions);
        }
        else if (status.FailedAt is not null)
        {
            batchEntry.FailedAt = DateTimeExtensions.FromUnix(status.FailedAt.Value);
            batchEntry.Status = status.Status;
            await SaveCuteBatchEntry(batchEntry, displayActions);
        }
        else if (status.CancelledAt is not null)
        {
            batchEntry.CancelledAt = DateTimeOffset.FromUnixTimeSeconds(status.CancelledAt.Value).UtcDateTime;
            batchEntry.Status = status.Status;
            await SaveCuteBatchEntry(batchEntry, displayActions);
        }

        return batchEntry;
    }

    private async Task ProcessBatchResults(
        IAsyncEnumerable<BatchJobResultResponse> jobResults,
        CuteContentGenerate cuteContentGenerateEntry,
        CuteContentGenerateBatch batchEntry,
        JArray queryResult,
        DisplayActions displayActions,
        Action<int, int>? progressUpdater,
        bool testOnly)
    {
        var entriesDict = queryResult.Cast<JObject>()
                .ToDictionary(e => e.SelectToken("sys.id")!.Value<string>()!);

        var entryCount = 1;

        batchEntry.CompletionTokens = 0;
        batchEntry.PromptTokens = 0;
        batchEntry.TotalTokens = 0;

        displayActions.DisplayBlankLine?.Invoke();
        displayActions.DisplayFormatted?.Invoke($"Downloading and applying results...");

        await foreach (var jobResult in jobResults)
        {
            progressUpdater?.Invoke(entryCount++, queryResult.Count);
            
            try
            {
                batchEntry.CompletionTokens += jobResult.Response.Body.Usage.CompletionTokens;
                batchEntry.PromptTokens += jobResult.Response.Body.Usage.PromptTokens;
                batchEntry.TotalTokens += jobResult.Response.Body.Usage.TotalTokens;

                var objectId = jobResult.CustomId.Split('|')[1];

                if (!entriesDict.TryGetValue(objectId, out var entry)) continue;

                var promptResult = jobResult.Response.Body.Choices[0].Message.Content;

                if (!testOnly)
                {
                    try
                    {
                        await UpdateContentfulEntry(cuteContentGenerateEntry, entry, promptResult, displayActions);
                        queryResult.Remove(entry);
                    }
                    catch (Exception ex)
                    {
                        var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
                        var entryKey = entry["key"]?.Value<string>() ?? "(unknown entry key)";
                        var entryTitle = entry["title"]?.Value<string>() ?? entry["name"]?.Value<string>() ?? "(unknown entry title)";
                        
                        _failures.Add(new GenerationFailure
                        {
                            EntryKey = entryKey,
                            EntryTitle = entryTitle,
                            EntryId = objectId,
                            ErrorMessage = errorMessage,
                            Stage = "Contentful Update (Batch)",
                            Exception = ex
                        });
                        
                        displayActions.DisplayAlert?.Invoke($"❌ Contentful update failed for [{entryKey}]: {errorMessage}");
                    }
                }
            }
            catch (Exception ex)
            {
                var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
                var objectId = "(unknown)";  
                try
                {
                    objectId = jobResult.CustomId.Split('|')[1];
                }
                catch
                {
                    // Ignore error parsing custom ID
                }
                
                _failures.Add(new GenerationFailure
                {
                    EntryKey = "(batch result)",
                    EntryTitle = "(batch result)",
                    EntryId = objectId,
                    ErrorMessage = errorMessage,
                    Stage = "Azure OpenAI Batch Result Item Processing",
                    Exception = ex
                });
                
                displayActions.DisplayAlert?.Invoke($"❌ Batch result processing failed for item: {errorMessage}");
            }
        }
    }

    private async Task SaveCuteBatchEntry(CuteContentGenerateBatch batchEntry, DisplayActions displayActions)
    {
        var entry = batchEntry.ToEntry(_contentLocales!.DefaultLocale);

        var latestEntry = await _contentfulConnection.GetManagementEntryAsync(
            entry.SystemProperties.Id,
            errorNotifier: (m) => displayActions.DisplayAlert?.Invoke(m.ToString().Snip(40))
        );

        await _contentfulConnection.CreateOrUpdateEntryAsync(
            entry.Fields,
            entry.SystemProperties.Id,
            latestEntry.SystemProperties.Version!.Value,
            errorNotifier: (m) => displayActions.DisplayAlert?.Invoke(m.ToString().Snip(40))
        );

        await _contentfulConnection.PublishEntryAsync(
            entry.SystemProperties.Id,
            latestEntry.SystemProperties.Version!.Value + 1,
            errorNotifier: (m) => displayActions.DisplayAlert?.Invoke(m.ToString().Snip(40))
        );
    }

    private async Task ListBatches(CuteContentGenerate cuteContentGenerateEntry, DisplayActions displayActions)
    {
        if (cuteContentGenerateEntry is null) return;

        displayActions.DisplayBlankLine?.Invoke();

        var azureOpenAiBatchProcessor = new AzureOpenAiBatchProcessor(_httpClient);

        displayActions.DisplayFormatted?.Invoke($"Getting batch status(es) from Azure Open AI at '{_httpClient.BaseAddress}'...");

        IReadOnlyList<CreateBatchJobResponse>? response;
        try
        {
            response = await azureOpenAiBatchProcessor.BatchJobStatusList();
            if (response == null)
            {
                throw new CliException("List batch status(es) from Azure Open AI failed.");
            }
        }
        catch (Exception ex)
        {
            var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
            
            _failures.Add(new GenerationFailure
            {
                EntryKey = "(batch list)",
                EntryTitle = "(batch list)",
                EntryId = "(batch list)",
                ErrorMessage = errorMessage,
                Stage = "Azure OpenAI Batch List",
                Exception = ex
            });
            
            displayActions.DisplayAlert?.Invoke($"❌ Azure OpenAI batch list failed: {errorMessage}");
            displayActions.DisplayBlankLine?.Invoke();
            return;
        }

        static DateTime? dd(int? i) => i is null ? null : DateTimeOffset.FromUnixTimeSeconds(i.Value).UtcDateTime;

        var batchEntries = _contentfulConnection
            .GetAllPreviewEntries<CuteContentGenerateBatch>()
            .Where(cb => cb.CuteContentGenerateEntry.Sys.Id == cuteContentGenerateEntry.Sys.Id)
            .ToDictionary(be => be.Key);

        displayActions.DisplayBlankLine?.Invoke();

        var batchNumber = response.Count;
        var listed = 0;

        foreach (var batchJobStatus in response.OrderByDescending(r => r.CreatedAt))
        {
            var uploadStatus = await azureOpenAiBatchProcessor.UploadStatus(batchJobStatus.InputFileId);

            if (uploadStatus is null)
            {
                continue;
            }

            var parts = uploadStatus.Filename.Split('-');
            var contentTypeSysId = parts[0];
            if (contentTypeSysId == "cute")
            {
                contentTypeSysId = $"cute-{parts[1]}";
            }

            if (!cuteContentGenerateEntry.Sys.Id.Equals(contentTypeSysId))
            {
                continue;
            }

            if (listed++ >= 5)
            {
                break;
            }

            var batchEntry = batchEntries.GetValueOrDefault(batchJobStatus.Id);

            displayActions.DisplayFormatted?.Invoke($"Batch number     : {batchNumber--:00000}");
            displayActions.DisplayFormatted?.Invoke($"Batch Id         : {batchJobStatus.Id}");
            displayActions.DisplayFormatted?.Invoke($"Status           : {batchJobStatus.Status}");
            displayActions.DisplayFormatted?.Invoke($"Created at       : {dd(batchJobStatus.CreatedAt):R}");
            displayActions.DisplayFormatted?.Invoke($"Completed at     : {dd(batchJobStatus.CompletedAt):R}");
            displayActions.DisplayFormatted?.Invoke($"Cancelled at     : {dd(batchJobStatus.CancelledAt):R}");
            displayActions.DisplayFormatted?.Invoke($"Failed at        : {dd(batchJobStatus.FailedAt):R}");
            displayActions.DisplayFormatted?.Invoke($"Expired at       : {dd(batchJobStatus.ExpiredAt):R}");
            displayActions.DisplayFormatted?.Invoke($"Output file      : {batchJobStatus.OutputFileId}");
            displayActions.DisplayFormatted?.Invoke($"Input file       : {batchJobStatus.InputFileId}");
            displayActions.DisplayFormatted?.Invoke($"Input file size  : {uploadStatus.Bytes / 1024:N0} Kb");
            displayActions.DisplayFormatted?.Invoke($"Cute key         : {cuteContentGenerateEntry.Key}");
            displayActions.DisplayFormatted?.Invoke($"Cute title       : {cuteContentGenerateEntry.Title}");
            if (batchEntry is null)
            {
                displayActions.DisplayRuler?.Invoke();
                continue;
            }
            displayActions.DisplayFormatted?.Invoke($"Content type     : {batchEntry.TargetContentType}");
            displayActions.DisplayFormatted?.Invoke($"Target Field     : {batchEntry.TargetField}");
            displayActions.DisplayFormatted?.Invoke($"Entries Count    : {batchEntry.TargetEntriesCount}");
            displayActions.DisplayFormatted?.Invoke($"Completion tokens: {batchEntry.CompletionTokens:N0}");
            displayActions.DisplayFormatted?.Invoke($"Prompt tokens    : {batchEntry.PromptTokens:N0}");
            displayActions.DisplayFormatted?.Invoke($"Total tokens     : {batchEntry.TotalTokens:N0}");
            displayActions.DisplayFormatted?.Invoke($"Overall status   : {batchEntry.Status}");

            displayActions.DisplayRuler?.Invoke();
        }
    }

    private async Task ProcessQueryResultsForModels(CuteContentGenerate cuteContentGenerateEntry, JArray queryResult,
        DisplayActions displayActions,
        Action<int, int>? progressUpdater,
        bool testOnly,
        string[] modelNames)
    {
        var first = true;

        foreach (var modelName in modelNames)
        {
            await ProcessQueryResults(cuteContentGenerateEntry, queryResult, displayActions, progressUpdater, testOnly, modelName, first);

            first = false;
        }
    }

    // A deploymentModel of "template" means the prompt is a Scriban template whose rendered
    // output is written to the field as-is, with no AI call.
    internal const string TemplateOnlyModel = "template";

    private static bool IsTemplateOnly(CuteContentGenerate cuteContentGenerateEntry) =>
        TemplateOnlyModel.Equals(cuteContentGenerateEntry.DeploymentModel?.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task ProcessQueryResultsTemplateOnly(CuteContentGenerate cuteContentGenerateEntry, JArray queryResult,
        DisplayActions displayActions,
        Action<int, int>? progressUpdater,
        bool testOnly)
    {
        var scriptObject = CreateScriptObject();

        var promptTemplate = Template.Parse(cuteContentGenerateEntry.Prompt);

        var variableName = cuteContentGenerateEntry.CuteDataQueryEntry.VariablePrefix.Trim('.');

        var recordNum = 1;
        var recordTotal = queryResult.Count;

        foreach (var entry in queryResult.Cast<JObject>())
        {
            progressUpdater?.Invoke(recordNum++, recordTotal);

            var entryKey = entry["key"]?.Value<string>() ?? "(unknown entry key)";
            var entryTitle = entry["title"]?.Value<string>() ?? entry["name"]?.Value<string>() ?? "(unknown entry title)";
            var entryId = entry.SelectToken("$.sys.id")?.Value<string>() ?? "(unknown entry id)";

            try
            {
                scriptObject.SetValue(variableName, entry, true);

                var result = FixFormatting(RenderTemplate(scriptObject, promptTemplate));

                displayActions.DisplayAlert?.Invoke($"[{entryKey}] : [{entryTitle}]");
                DisplayLines(result, displayActions.DisplayNormal);
                displayActions.DisplayBlankLine?.Invoke();

                if (!testOnly)
                {
                    await UpdateContentfulEntry(cuteContentGenerateEntry, entry, result, displayActions);
                }
            }
            catch (Exception ex)
            {
                var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
                _failures.Add(new GenerationFailure
                {
                    EntryKey = entryKey,
                    EntryTitle = entryTitle,
                    EntryId = entryId,
                    ErrorMessage = errorMessage,
                    Stage = "Template Processing",
                    Exception = ex
                });
                displayActions.DisplayAlert?.Invoke($"❌ Template processing failed: {errorMessage}");
            }
            finally
            {
                scriptObject.Remove(variableName);
            }
        }
    }

    private async Task ProcessQueryResults(CuteContentGenerate cuteContentGenerateEntry, JArray queryResult,
        DisplayActions displayActions,
        Action<int, int>? progressUpdater,
        bool testOnly,
        string? modelName = null,
        bool displaySystemMessageAndPrompt = true)
    {
        var scriptObject = CreateScriptObject();

        var chatClient = CreateChatClient(modelName, displayActions);

        var chatCompletionOptions = new ChatCompletionOptions();

        if (cuteContentGenerateEntry.MaxTokenLimit.HasValue)
        {
            chatCompletionOptions.MaxOutputTokenCount = cuteContentGenerateEntry.MaxTokenLimit;
        }
        if (cuteContentGenerateEntry.Temperature.HasValue)
        {
            chatCompletionOptions.Temperature = (float)cuteContentGenerateEntry.Temperature;
        }
        if (cuteContentGenerateEntry.FrequencyPenalty.HasValue)
        {
            chatCompletionOptions.FrequencyPenalty = (float)cuteContentGenerateEntry.FrequencyPenalty;
        }
        if (cuteContentGenerateEntry.PresencePenalty.HasValue)
        {
            chatCompletionOptions.PresencePenalty = (float)cuteContentGenerateEntry.PresencePenalty;
        }
        if (cuteContentGenerateEntry.TopP.HasValue)
        {
            chatCompletionOptions.TopP = (float)cuteContentGenerateEntry.TopP;
        }

        if (modelName is null)
        {
            modelName = cuteContentGenerateEntry.DeploymentModel;
            if (string.IsNullOrWhiteSpace(modelName))
            {
                modelName = null;
            }
        }

        var promptTemplate = Template.Parse(cuteContentGenerateEntry.Prompt);

        var systemTemplate = Template.Parse(cuteContentGenerateEntry.SystemMessage);

        var variableName = cuteContentGenerateEntry.CuteDataQueryEntry.VariablePrefix.Trim('.');

        var recordNum = 1;
        var recordTotal = queryResult.Count;

        foreach (var entry in queryResult.Cast<JObject>())
        {
            progressUpdater?.Invoke(recordNum++, recordTotal);

            var entryKey = entry["key"]?.Value<string>()
                ?? "(unknown entry key)";

            var entryTitle = entry["title"]?.Value<string>()
                ?? entry["name"]?.Value<string>()
                ?? "(unknown entry title)";

            var entryId = entry.SelectToken("$.sys.id")?.Value<string>() ?? "(unknown entry id)";

            displayActions.DisplayAlert?.Invoke($"[{entryKey}] : [{entryTitle}]");
            displayActions.DisplayBlankLine?.Invoke();

            try
            {
                scriptObject.SetValue(variableName, entry, true);

                var systemMessage = RenderTemplate(scriptObject, systemTemplate);

                var prompt = RenderTemplate(scriptObject, promptTemplate);

                displayActions.DisplayRuler?.Invoke();

                if (displaySystemMessageAndPrompt)
                {
                    displayActions.DisplayHeading?.Invoke("System Message:");

                    DisplayLines(systemMessage, displayActions.DisplayDim);

                    displayActions.DisplayBlankLine?.Invoke();

                    displayActions.DisplayHeading?.Invoke("Prompt:");

                    DisplayLines(prompt, displayActions.DisplayDim);
                }

                displayActions.DisplayBlankLine?.Invoke();

                var modelNameAsString = modelName == null ? string.Empty : $"[{modelName}] ";

                displayActions.DisplayHeading?.Invoke($"{modelNameAsString}Response:");

                string promptResult;
                try
                {
                    promptResult = FixFormatting(await SendPromptWithContentFilterFallback(chatClient, chatCompletionOptions, systemMessage, prompt, cuteContentGenerateEntry, displayActions));
                    DisplayLines(promptResult, displayActions.DisplayNormal);
                }
                catch (Exception ex)
                {
                    var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
                    _failures.Add(new GenerationFailure
                    {
                        EntryKey = entryKey,
                        EntryTitle = entryTitle,
                        EntryId = entryId,
                        ErrorMessage = errorMessage,
                        Stage = "AI Generation",
                        Exception = ex
                    });
                    displayActions.DisplayAlert?.Invoke($"❌ AI generation failed: {errorMessage}");
                    continue; // Skip to next entry
                }

                displayActions.DisplayBlankLine?.Invoke();

                if (!testOnly)
                {
                    try
                    {
                        await UpdateContentfulEntry(cuteContentGenerateEntry, entry, promptResult, displayActions);
                    }
                    catch (Exception ex)
                    {
                        var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
                        _failures.Add(new GenerationFailure
                        {
                            EntryKey = entryKey,
                            EntryTitle = entryTitle,
                            EntryId = entryId,
                            ErrorMessage = errorMessage,
                            Stage = "Contentful Update",
                            Exception = ex
                        });
                        displayActions.DisplayAlert?.Invoke($"❌ Contentful update failed: {errorMessage}");
                    }
                }
            }
            catch (Exception ex)
            {
                var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
                _failures.Add(new GenerationFailure
                {
                    EntryKey = entryKey,
                    EntryTitle = entryTitle,
                    EntryId = entryId,
                    ErrorMessage = errorMessage,
                    Stage = "Template Processing",
                    Exception = ex
                });
                displayActions.DisplayAlert?.Invoke($"❌ Template processing failed: {errorMessage}");
            }
            finally
            {
                scriptObject.Remove(variableName);
            }
        }
    }

    private async Task ProcessQueryResultsInBatch(CuteContentGenerate cuteContentGenerateEntry, JArray queryResult, DisplayActions displayActions, Action<int, int>? progressUpdater, bool testOnly)
    {
        var batchStatus = await GetOpenBatchEntry(cuteContentGenerateEntry, queryResult, displayActions, progressUpdater, testOnly);

        if (batchStatus?.IsPending() ?? false)
        {
            displayActions.DisplayBlankLine?.Invoke();
            displayActions.DisplayFormatted?.Invoke($"The batch job submitted on {batchStatus.CreatedAt:O} is still in progress. ({batchStatus.Status})");
            return;
        }

        var scriptObject = CreateScriptObject();

        var promptTemplate = Template.Parse(cuteContentGenerateEntry.Prompt);

        var systemTemplate = Template.Parse(cuteContentGenerateEntry.SystemMessage);

        var variableName = cuteContentGenerateEntry.CuteDataQueryEntry.VariablePrefix.Trim('.');

        var recordNum = 1;

        var recordTotal = queryResult.Count;

        var jobs = new List<AzureOpenAiBatchRequest>();

        var options = _azureOpenAiOptionsProvider.GetAzureOpenAIClientOptions();

        foreach (var entry in queryResult.Cast<JObject>())
        {
            progressUpdater?.Invoke(recordNum++, recordTotal);

            if (EntryHasExistingContent(cuteContentGenerateEntry, entry) && !testOnly)
            {
                continue;
            }

            scriptObject.SetValue(variableName, entry, true);

            var job = new AzureOpenAiBatchRequest
            {
                CustomId = $"{cuteContentGenerateEntry.Sys.Id}|{entry.SelectToken("sys.id")}",
                Method = "POST",
                Url = "/chat/completions",
                Body = new BatchRequestBody
                {
                    Model = $"{options.DeploymentName}-batch",
                    Messages =
                    [
                        new ()
                        {
                            Role = "system",
                            Content = RenderTemplate(scriptObject, systemTemplate)
                        },
                        new ()
                        {
                            Role = "user",
                            Content = RenderTemplate(scriptObject, promptTemplate)
                        },
                    ]
                }
            };

            scriptObject.Remove(variableName);

            jobs.Add(job);
        };

        if (jobs.Count == 0)
        {
            displayActions.DisplayBlankLine?.Invoke();
            displayActions.DisplayFormatted?.Invoke($"No new content to generate...");
            return;
        }

        displayActions.DisplayBlankLine?.Invoke();

        var azureOpenAiBatchProcessor = new AzureOpenAiBatchProcessor(_httpClient);

        displayActions.DisplayFormatted?.Invoke($"Uploading to Azure Open AI at '{options.Endpoint}'...");
        displayActions.DisplayBlankLine?.Invoke();

        BatchFileUploadResponse? response;
        try
        {
            response = await azureOpenAiBatchProcessor.UploadRequests(jobs);
            if (response == null)
            {
                throw new CliException("Batch file upload to Azure Open AI failed.");
            }
        }
        catch (Exception ex)
        {
            var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
            
            // Add a failure for each job that couldn't be uploaded
            foreach (var job in jobs)
            {
                var entryInfo = ExtractEntryInfoFromCustomId(job.CustomId);
                _failures.Add(new GenerationFailure
                {
                    EntryKey = entryInfo.EntryKey,
                    EntryTitle = entryInfo.EntryTitle,
                    EntryId = entryInfo.EntryId,
                    ErrorMessage = errorMessage,
                    Stage = "Azure OpenAI Batch Upload",
                    Exception = ex
                });
            }
            
            displayActions.DisplayAlert?.Invoke($"❌ Azure OpenAI batch upload failed: {errorMessage}");
            displayActions.DisplayBlankLine?.Invoke();
            return;
        }

        displayActions.DisplayFormatted?.Invoke($"File reference from Azure is '{response.Id}'...");
        displayActions.DisplayBlankLine?.Invoke();

        BatchFileUploadResponse? completedResponse;
        try
        {
            completedResponse = await azureOpenAiBatchProcessor.WaitForUploadCompleted(response);
        }
        catch (Exception ex)
        {
            var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
            
            // Add a failure for each job that couldn't be processed
            foreach (var job in jobs)
            {
                var entryInfo = ExtractEntryInfoFromCustomId(job.CustomId);
                _failures.Add(new GenerationFailure
                {
                    EntryKey = entryInfo.EntryKey,
                    EntryTitle = entryInfo.EntryTitle,
                    EntryId = entryInfo.EntryId,
                    ErrorMessage = errorMessage,
                    Stage = "Azure OpenAI Upload Processing",
                    Exception = ex
                });
            }
            
            displayActions.DisplayAlert?.Invoke($"❌ Azure OpenAI upload processing failed: {errorMessage}");
            displayActions.DisplayBlankLine?.Invoke();
            return;
        }

        displayActions.DisplayFormatted?.Invoke($"File upload completed for '{response.Id}' ({completedResponse.Bytes:N0} bytes)...");
        displayActions.DisplayBlankLine?.Invoke();

        displayActions.DisplayFormatted?.Invoke($"Creating batch job for cute batch '{azureOpenAiBatchProcessor.Id}'...");
        displayActions.DisplayBlankLine?.Invoke();

        CreateBatchJobResponse? createBatchJobResponse;
        try
        {
            createBatchJobResponse = await azureOpenAiBatchProcessor.CreateBatchJob(completedResponse);
            if (createBatchJobResponse == null)
            {
                throw new CliException("Batch job creation on Azure Open AI failed.");
            }
        }
        catch (Exception ex)
        {
            var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
            
            // Add a failure for each job that couldn't be processed
            foreach (var job in jobs)
            {
                var entryInfo = ExtractEntryInfoFromCustomId(job.CustomId);
                _failures.Add(new GenerationFailure
                {
                    EntryKey = entryInfo.EntryKey,
                    EntryTitle = entryInfo.EntryTitle,
                    EntryId = entryInfo.EntryId,
                    ErrorMessage = errorMessage,
                    Stage = "Azure OpenAI Batch Job Creation",
                    Exception = ex
                });
            }
            
            displayActions.DisplayAlert?.Invoke($"❌ Azure OpenAI batch job creation failed: {errorMessage}");
            displayActions.DisplayBlankLine?.Invoke();
            return;
        }

        displayActions.DisplayFormatted?.Invoke($"Created Azure batch '{createBatchJobResponse.Id}'...");
        displayActions.DisplayBlankLine?.Invoke();

        CreateBatchJobResponse? batchJobStatus;
        try
        {
            batchJobStatus = await azureOpenAiBatchProcessor.BatchJobStatus(createBatchJobResponse);
            if (batchJobStatus == null)
            {
                throw new CliException("Batch job status failed on Azure Open AI.");
            }
        }
        catch (Exception ex)
        {
            var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
            
            // Add a failure for each job that couldn't be processed
            foreach (var job in jobs)
            {
                var entryInfo = ExtractEntryInfoFromCustomId(job.CustomId);
                _failures.Add(new GenerationFailure
                {
                    EntryKey = entryInfo.EntryKey,
                    EntryTitle = entryInfo.EntryTitle,
                    EntryId = entryInfo.EntryId,
                    ErrorMessage = errorMessage,
                    Stage = "Azure OpenAI Batch Status Check",
                    Exception = ex
                });
            }
            
            displayActions.DisplayAlert?.Invoke($"❌ Azure OpenAI batch status check failed: {errorMessage}");
            displayActions.DisplayBlankLine?.Invoke();
            return;
        }

        displayActions.DisplayFormatted?.Invoke($"Azure batch '{createBatchJobResponse.Id}' has status of '{batchJobStatus.Status}'...");
        displayActions.DisplayBlankLine?.Invoke();

        var cuteBatchContentType = CuteContentGenerateBatchContentType.GetContentType((await _contentfulConnection.GetDefaultLocaleAsync()).Code);

        var serializer = new EntrySerializer(cuteBatchContentType, _contentLocales!);

        var batchFlatEntry = serializer.CreateNewFlatEntry();

        var createdDate = DateTimeOffset.FromUnixTimeSeconds(createBatchJobResponse.CreatedAt).UtcDateTime;

        batchFlatEntry["key.en"] = createBatchJobResponse.Id;
        batchFlatEntry["title.en"] = $"{cuteContentGenerateEntry.Title} - {createdDate:O}";
        batchFlatEntry["cuteContentGenerateEntry.en"] = cuteContentGenerateEntry.Sys.Id;
        batchFlatEntry["status.en"] = createBatchJobResponse.Status;
        batchFlatEntry["createdAt.en"] = createdDate;
        batchFlatEntry["targetContentType.en"] = GraphQLUtilities.GetContentTypeId(cuteContentGenerateEntry.CuteDataQueryEntry.Query);
        batchFlatEntry["targetField.en"] = cuteContentGenerateEntry.PromptOutputContentField;
        batchFlatEntry["targetEntriesCount.en"] = jobs.Count;

        var batchEntry = serializer.DeserializeEntry(batchFlatEntry);

        batchEntry.SystemProperties.ContentType = cuteBatchContentType;

        await _contentfulConnection.CreateOrUpdateEntryAsync(
            batchEntry.Fields,
            batchEntry.SystemProperties.Id, version: 0,
            errorNotifier: (m) => displayActions.DisplayAlert?.Invoke(m.ToString().Snip(40))
        );

        await _contentfulConnection.PublishEntryAsync(
            batchEntry.SystemProperties.Id,
            version: 1,
            errorNotifier: (m) => displayActions.DisplayAlert?.Invoke(m.ToString().Snip(40))
        );

        displayActions.DisplayFormatted?.Invoke($"Created {"cuteContentGenerateBatch"} entry to track batch progress.");
        displayActions.DisplayBlankLine?.Invoke();
    }

    private async Task ProcessQueryResultsInParallel(CuteContentGenerate cuteContentGenerateEntry, JArray queryResult,
            DisplayActions displayActions,
            Action<int, int>? progressUpdater,
            bool testOnly,
            string? modelName = null,
            bool displaySystemMessageAndPrompt = true)
    {
        var scriptObject = CreateScriptObject();

        var promptTemplate = Template.Parse(cuteContentGenerateEntry.Prompt);

        var systemTemplate = Template.Parse(cuteContentGenerateEntry.SystemMessage);

        var variableName = cuteContentGenerateEntry.CuteDataQueryEntry.VariablePrefix.Trim('.');

        var recordNum = 1;

        var recordTotal = queryResult.Count;

        var jobs = new List<GenerateJob>();

        foreach (var entry in queryResult.Cast<JObject>())
        {
            progressUpdater?.Invoke(recordNum++, recordTotal);

            if (EntryHasExistingContent(cuteContentGenerateEntry, entry) && !testOnly)
            {
                continue;
            }

            scriptObject.SetValue(variableName, entry, true);

            var job = new GenerateJob
            {
                EntryKey = entry["key"]?.Value<string>()
                    ?? "(unknown entry key)",

                EntryTitle = entry["title"]?.Value<string>()
                    ?? entry["name"]?.Value<string>()
                    ?? "(unknown entry title)",

                SystemMessage = RenderTemplate(scriptObject, systemTemplate),

                Prompt = RenderTemplate(scriptObject, promptTemplate),

                Entry = entry
            };

            scriptObject.Remove(variableName);

            jobs.Add(job);
        }

        var chatClient = CreateChatClient(modelName, displayActions);

        var chatCompletionOptions = new ChatCompletionOptions();

        if (cuteContentGenerateEntry.MaxTokenLimit.HasValue)
        {
            chatCompletionOptions.MaxOutputTokenCount = cuteContentGenerateEntry.MaxTokenLimit;
        }
        if (cuteContentGenerateEntry.Temperature.HasValue)
        {
            chatCompletionOptions.Temperature = (float)cuteContentGenerateEntry.Temperature;
        }
        if (cuteContentGenerateEntry.FrequencyPenalty.HasValue)
        {
            chatCompletionOptions.FrequencyPenalty = (float)cuteContentGenerateEntry.FrequencyPenalty;
        }
        if (cuteContentGenerateEntry.PresencePenalty.HasValue)
        {
            chatCompletionOptions.PresencePenalty = (float)cuteContentGenerateEntry.PresencePenalty;
        }
        if (cuteContentGenerateEntry.TopP.HasValue)
        {
            chatCompletionOptions.TopP = (float)cuteContentGenerateEntry.TopP;
        }

        if (modelName is null)
        {
            modelName = cuteContentGenerateEntry.DeploymentModel;
            if (string.IsNullOrWhiteSpace(modelName))
            {
                modelName = null;
            }
        }

        var modelNameAsString = modelName == null ? string.Empty : $"[{modelName}] ";

        var jobNum = 1;

        var jobTotal = jobs.Count;

        var taskList = new List<GenerateJob>();

        var lastJob = jobs.LastOrDefault();

        foreach (var job in jobs)
        {
            progressUpdater?.Invoke(jobNum++, jobTotal);

            job.GenerateTask = SendPromptWithContentFilterFallback(chatClient, chatCompletionOptions, job.SystemMessage, job.Prompt, cuteContentGenerateEntry, displayActions);

            taskList.Add(job);

            if (taskList.Count < 25 && job != lastJob) continue;

            displayActions.DisplayBlankLine?.Invoke();

            displayActions.DisplayFormatted?.Invoke($"Generating content for {taskList.Count} entries...");

            // Wait for all generation tasks, handling failures silently
            try
            {
                await Task.WhenAll(taskList.Select(j => j.GenerateTask).ToArray());
            }
            catch
            {
                // Silently continue - individual task failures will be handled below
            }

            displayActions.DisplayBlankLine?.Invoke();

            var updateTasks = new List<Task>();

            foreach (var completedJob in taskList)
            {
                var entryId = completedJob.Entry.SelectToken("$.sys.id")?.Value<string>() ?? "(unknown entry id)";

                displayActions.DisplayAlert?.Invoke($"[{completedJob.EntryKey}] : [{completedJob.EntryTitle}]");
                displayActions.DisplayBlankLine?.Invoke();

                displayActions.DisplayRuler?.Invoke();

                if (displaySystemMessageAndPrompt)
                {
                    displayActions.DisplayHeading?.Invoke("System Message:");

                    DisplayLines(completedJob.SystemMessage, displayActions.DisplayDim);

                    displayActions.DisplayBlankLine?.Invoke();

                    displayActions.DisplayHeading?.Invoke("Prompt:");

                    DisplayLines(completedJob.Prompt, displayActions.DisplayDim);
                }

                displayActions.DisplayBlankLine?.Invoke();

                displayActions.DisplayHeading?.Invoke($"{modelNameAsString}Response:");

                // Check if the generation task failed
                if (completedJob.GenerateTask.IsFaulted)
                {
                    var ex = completedJob.GenerateTask.Exception?.GetBaseException() ?? completedJob.GenerateTask.Exception;
                    var errorMessage = ex?.Message.Length > 100 ? ex.Message[..100] + "..." : ex?.Message ?? "Unknown error";
                    _failures.Add(new GenerationFailure
                    {
                        EntryKey = completedJob.EntryKey,
                        EntryTitle = completedJob.EntryTitle,
                        EntryId = entryId,
                        ErrorMessage = errorMessage,
                        Stage = "AI Generation",
                        Exception = ex
                    });
                    displayActions.DisplayAlert?.Invoke($"❌ AI generation failed: {errorMessage}");
                    displayActions.DisplayBlankLine?.Invoke();
                    continue;
                }

                var promptResult = FixFormatting(completedJob.GenerateTask.Result);

                DisplayLines(promptResult, displayActions.DisplayNormal);

                displayActions.DisplayBlankLine?.Invoke();

                if (!testOnly)
                {
                    // Wrap the update task to handle failures
                    var updateTask = Task.Run(async () =>
                    {
                        try
                        {
                            await UpdateContentfulEntry(cuteContentGenerateEntry, completedJob.Entry, promptResult, displayActions);
                        }
                        catch (Exception ex)
                        {
                            var errorMessage = ex.Message.Length > 100 ? ex.Message[..100] + "..." : ex.Message;
                            _failures.Add(new GenerationFailure
                            {
                                EntryKey = completedJob.EntryKey,
                                EntryTitle = completedJob.EntryTitle,
                                EntryId = entryId,
                                ErrorMessage = errorMessage,
                                Stage = "Contentful Update",
                                Exception = ex
                            });
                            displayActions.DisplayAlert?.Invoke($"❌ Contentful update failed: {errorMessage}");
                        }
                    });
                    updateTasks.Add(updateTask);
                }
            }

            if (updateTasks.Count > 0)
            {
                displayActions.DisplayBlankLine?.Invoke();

                displayActions.DisplayFormatted?.Invoke($"Saving {updateTasks.Count} entries...");

                // Wait for all update tasks, handling failures silently
                try
                {
                    await Task.WhenAll(updateTasks);
                }
                catch
                {
                    // Silently continue - individual task failures are already handled
                }

                displayActions.DisplayBlankLine?.Invoke();
            }

            taskList.Clear();
        }
    }

    // makes sure all bullets are consistently formatted ("- ")
    // ..removes blank lines
    // ..and trims leading spaces
    private static string FixFormatting(ReadOnlySpan<char> spanInput)
    {
        var result = new StringBuilder(spanInput.Length);

        int lineStart = 0;
        while (lineStart < spanInput.Length)
        {
            // Find the end of the current line
            int lineEnd = spanInput[lineStart..].IndexOfAny('\r', '\n');
            if (lineEnd == -1)
            {
                lineEnd = spanInput.Length;
            }
            else
            {
                lineEnd += lineStart; // Adjust to the actual index in spanInput
            }

            // Extract the current line as a span
            ReadOnlySpan<char> line = spanInput[lineStart..lineEnd];

            // Move to the next line for the next iteration, handling \r\n
            if (lineEnd < spanInput.Length - 1 && spanInput[lineEnd] == '\r' && spanInput[lineEnd + 1] == '\n')
            {
                lineStart = lineEnd + 2; // Skip both \r and \n
            }
            else
            {
                lineStart = lineEnd + 1; // Skip just the \r or \n
            }

            // Trim the leading spaces
            line = line.TrimStart();

            if (line.Length == 0)
            {
                // Skip blank lines
                continue;
            }

            // Check if the line starts with '*', '-', or '+'
            if (line.Length > 0 && (line[0] == '*' || line[0] == '-' || line[0] == '+'))
            {
                // Replace with "- " and remove spaces after it
                result.Append('-');
                result.Append(' ');

                // Find the first non-space after * or - or +
                int firstNonSpaceIndex = 1;
                while (firstNonSpaceIndex < line.Length && line[firstNonSpaceIndex] == ' ')
                {
                    firstNonSpaceIndex++;
                }

                result.Append(line[firstNonSpaceIndex..]);
            }
            else
            {
                // Append the line as is if it doesn't start with the special characters
                result.Append(line);
            }

            result.AppendLine(); // Add a newline after processing each line
        }

        // Remove the last newline without allocating a new string
        if (result.Length > 0 && result[^1] == '\n')
        {
            result.Length--; // Remove '\n'
            if (result.Length > 0 && result[^1] == '\r')
            {
                result.Length--; // Remove '\r'
            }
        }

        return result.ToString();
    }

    private static void DisplayLines(ReadOnlySpan<char> input, Action<string>? displayAction, int maxLineLength = 80)
    {
        if (displayAction == null)
            return;

        while (!input.IsEmpty)
        {
            // Find the maximum slice we can take for this line
            var length = Math.Min(maxLineLength, input.Length);
            var slice = input[..length]; // Using the range operator here for slicing

            // Find the first occurrence of \r or \n
            var firstNewlineIndex = slice.IndexOfAny('\r', '\n');
            // Find the last occurrence of a space
            var lastSpaceIndex = slice.LastIndexOf(' ');

            if (lastSpaceIndex != -1 && firstNewlineIndex > lastSpaceIndex)
            {
                lastSpaceIndex = -1;
            }

            if (lastSpaceIndex != -1 && length < maxLineLength)
            {
                lastSpaceIndex = -1;
            }

            // Break at the first newline character
            if (firstNewlineIndex != -1 && (firstNewlineIndex < lastSpaceIndex || lastSpaceIndex == -1))
            {
                displayAction(slice[..firstNewlineIndex].ToString()); // Using range operator

                // Handle \r\n as a single line break
                if (firstNewlineIndex + 1 < input.Length && input[firstNewlineIndex] == '\r' && input[firstNewlineIndex + 1] == '\n')
                    input = input[(firstNewlineIndex + 2)..]; // Skip \r\n using range
                else
                    input = input[(firstNewlineIndex + 1)..]; // Skip \r or \n using range

                continue;
            }

            // Break at the last space if no newline is found earlier
            if (lastSpaceIndex != -1)
            {
                displayAction(slice[..lastSpaceIndex].ToString()); // Using range operator
                input = input[(lastSpaceIndex + 1)..]; // Skip the space using range
                continue;
            }

            // If no space or newline was found, just break at max length
            displayAction(slice.ToString());
            input = input[length..]; // Move to the next chunk using range operator
        }
    }

    private static bool EntryHasExistingContent(CuteContentGenerate cuteContentGenerateEntry, JObject entry, string? fallbackValue = null)
    {
        var content = entry.SelectToken(cuteContentGenerateEntry.PromptOutputContentField);

        if (content.IsNull()) return false;

        if (!string.IsNullOrEmpty(fallbackValue))
        {
            if (fallbackValue == content.ConvertObjectToJsonString())
            {
                return false;
            }
        }

        if (content is JArray jArray)
        {
            return jArray.Count > 0;
        }

        if (content is JObject jObj)
        {
            return jObj.HasValues;
        }

        if (string.IsNullOrWhiteSpace(content?.Value<string>())) return false;

        return true;
    }

    Dictionary<string, string> fallbackValues = new Dictionary<string, string>();
    private async Task<bool> EntryHasExistingContentWithFallback(CuteContentGenerate cuteContentGenerateEntry, JObject entry, string locale)
    {
        var defaultLocale = await _contentfulConnection.GetDefaultLocaleAsync();
        string? fallbackValue = null;
        var id = entry.SelectToken("$.sys.id")?.Value<string>() ?? throw new CliException("The query needs to return a 'sys.id' for each item.");

        var content = entry.SelectToken(cuteContentGenerateEntry.PromptOutputContentField);

        if (defaultLocale.Code != locale)
        {
            if (id != null && fallbackValues.ContainsKey(id))
            {
                fallbackValue = fallbackValues[id];
            }
        }
        else
        {
            fallbackValues[id] = content.ConvertObjectToJsonString();
        }

        return EntryHasExistingContent(cuteContentGenerateEntry, entry, fallbackValue);
    }

    private async Task UpdateContentfulEntry(CuteContentGenerate cuteContentGenerateEntry, JObject entry, string promptResult, DisplayActions displayActions)
    {
        var id = entry.SelectToken("$.sys.id")?.Value<string>() ??
            throw new CliException("The query needs to return a 'sys.id' for each item.");

        var obj = await _contentfulConnection.GetManagementEntryAsync(id,
            errorNotifier: (m) => displayActions.DisplayAlert?.Invoke(m.ToString().Snip(40)));

        var fields = obj.Fields as JObject ??
            throw new CliException("Weird! The entry does not have any fields?? I'd run without looking back..");

        var contentTypeId = obj.SystemProperties.ContentType.SystemProperties.Id;

        var contentType = (_withContentTypes?[contentTypeId])
            ?? throw new CliException($"The content type '{contentTypeId}' was not resolved. Did you call '.WithContentTypes' method first?");

        var fieldId = cuteContentGenerateEntry.PromptOutputContentField;

        var fieldDefinition = contentType.Fields.FirstOrDefault(f => f.Id == fieldId)
            ?? throw new CliException($"The field '{fieldId}' was not found in the content type '{contentTypeId}'.");

        var oldValueRef = fields[fieldId];

        var locale = cuteContentGenerateEntry.Locale ?? _contentLocales?.DefaultLocale ?? "en";

        if (oldValueRef is null)
        {
            oldValueRef = new JObject()
            {
                [locale] = null
            };
            fields[fieldId] = oldValueRef;
        }

        var oldValue = oldValueRef[locale];

        if (oldValue is JArray jArray)
        {
            if (jArray.Count == 0)
            {
                oldValue = null;
            }
        }

        var isReviewJob = UsesGoogleReviews(cuteContentGenerateEntry);

        if (!isReviewJob && !string.IsNullOrWhiteSpace(oldValue?.ToString())) return;

        // Publishing an entry with an editor's unfinished draft would push that draft live.
        if (isReviewJob && !IsCleanlyPublished(obj.SystemProperties, out var notCleanReason))
        {
            AddFailure(entry, id, "Review snapshot", $"Left unchanged: {notCleanReason}.", displayActions);
            return;
        }

        JToken? replaceValue = fieldDefinition.Type switch
        {
            "Symbol" => ToSingleLine(promptResult),
            "Text" => promptResult,
            "Object" => ToObject(promptResult, displayActions),
            "RichText" => ToRichText(promptResult),
            "Array" => ToArray(promptResult, fieldDefinition.Items, fieldId, fieldDefinition),
            _ => throw new CliException($"Field '{fieldId}' is of type '{fieldDefinition.Type}' which can't store prompt results."),
        };

        // Car park and facilities jobs: the model only picks Google place ids - rebuild the stored value from Google's data.
        if (replaceValue is not null && fieldDefinition.Type == "Object")
        {
            if (UsesNearbyCarParks(cuteContentGenerateEntry))
            {
                replaceValue = HydrateNearbyCarParks(replaceValue, entry);
            }
            else if (UsesNearbyFacilities(cuteContentGenerateEntry))
            {
                replaceValue = HydrateNearestFacilities(replaceValue, entry);
            }
            else if (isReviewJob)
            {
                var snapshot = HydrateGoogleReviewSnapshot(cuteContentGenerateEntry, replaceValue, entry, id, displayActions);

                if (snapshot is null) return;

                if (CuteFunctions.GoogleReviewSnapshotsMatch(oldValue, snapshot))
                {
                    displayActions.DisplayDim?.Invoke($"[{entry["key"]}] review snapshot unchanged.");
                    return;
                }

                replaceValue = snapshot;
            }
        }

        if (replaceValue is null || (fieldDefinition.Type == "Symbol" && string.IsNullOrWhiteSpace(replaceValue.ToString())))
        {
            _displayAction?.Invoke($"The AI result for entry '{id}' could not be converted to '{fieldDefinition.Type}' for field '{fieldId}'. ('{promptResult}')");
            return;
        }

        oldValueRef[locale] = replaceValue;

        await _contentfulConnection.CreateOrUpdateEntryAsync(obj, obj.SystemProperties.Version,
            errorNotifier: (m) => displayActions?.DisplayAlert?.Invoke(m.ToString().Snip(40))
        );

        _updatedEntryIds.TryAdd(id, 0);
    }

    internal static bool UsesGoogleReviews(CuteContentGenerate cuteContentGenerateEntry) =>
        cuteContentGenerateEntry.Prompt?.Contains("cute.google_reviews", StringComparison.Ordinal) == true;

    private void PrepareGoogleReviewRun(CuteContentGenerate cuteContentGenerateEntry, DisplayActions displayActions)
    {
        CuteFunctions.ContentfulConnection = _contentfulConnection;
        ConfigureUberallApiKey();

        // {{ cute.google_reviews dataLocation "changed" }} (or "changed:72"): refresh only centres with
        // review activity in the window, plus centres with no snapshot yet. The full run catches deletions.
        var lookbackHours = CuteFunctions.GetGoogleReviewChangedLookbackHours(cuteContentGenerateEntry.Prompt);
        var changedSince = lookbackHours is null ? (DateTime?)null : DateTime.UtcNow.AddHours(-lookbackHours.Value);

        CuteFunctions.StartGoogleReviewRun(changedSince);

        CuteFunctions.ReviewProgress = displayActions.DisplayDim is { } dim ? line => dim(line) : null;

        if (changedSince is not null)
        {
            // DisplayFormatted highlights its arguments and ignores format strings: pass plain text.
            var since = changedSince.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "Z";
            var window = $"{lookbackHours} hours";
            displayActions.DisplayFormatted?.Invoke($"Changed-only run: centres with Google review activity since {since} ({window}), and centres with no snapshot yet.");
            displayActions.DisplayBlankLine?.Invoke();
        }
    }

    private void ConfigureUberallApiKey()
    {
        if (_appSettings.TryGetValue("Cute__UberallApiKey", out var uberallApiKey) && !string.IsNullOrWhiteSpace(uberallApiKey))
        {
            CuteFunctions.UberallApiKey = uberallApiKey;
        }
    }

    // Review job: the model only gives verdicts - build the stored value from Uberall's data and run the QA checks.
    private JObject? HydrateGoogleReviewSnapshot(CuteContentGenerate cuteContentGenerateEntry, JToken modelResult, JObject entry, string id, DisplayActions displayActions)
    {
        // Batch results can be processed in a later run, before any prompt has been rendered.
        CuteFunctions.ContentfulConnection = _contentfulConnection;
        ConfigureUberallApiKey();

        var problems = new List<string>();
        var softFlags = new List<string>();

        var model = string.IsNullOrWhiteSpace(cuteContentGenerateEntry.DeploymentModel) ? "default" : cuteContentGenerateEntry.DeploymentModel;

        var snapshot = CuteFunctions.BuildGoogleReviewSnapshotField(modelResult, entry, model, problems, softFlags);

        foreach (var flag in softFlags)
        {
            displayActions.DisplayAlert?.Invoke($"[{entry["key"]}] review flag for a person to check (not blocking): {flag}");
        }

        if (snapshot is null)
        {
            AddFailure(entry, id, "Review QA", $"Left unchanged: {string.Join("; ", problems)}", displayActions);
        }

        return snapshot;
    }

    internal static bool IsCleanlyPublished(SystemProperties sys, out string reason)
    {
        if (sys.ArchivedVersion is not null)
        {
            reason = "entry is archived";
            return false;
        }

        if (sys.PublishedVersion is null)
        {
            reason = "entry has never been published";
            return false;
        }

        if (sys.Version != sys.PublishedVersion + 1)
        {
            reason = "entry has unpublished changes";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static string SkipReasonGroup(string reason)
    {
        if (reason.StartsWith("closed on", StringComparison.Ordinal)) return "closed";

        var cut = reason.IndexOfAny(['(', ':']);

        return (cut > 0 ? reason[..cut] : reason).Trim();
    }

    private void AddFailure(JObject entry, string id, string stage, string message, DisplayActions displayActions)
    {
        displayActions.DisplayAlert?.Invoke($"[{entry["key"]}] {message}");

        lock (_failures)
        {
            _failures.Add(new GenerationFailure
            {
                EntryKey = entry["key"]?.Value<string>() ?? "(unknown entry key)",
                EntryTitle = entry["name"]?.Value<string>() ?? string.Empty,
                EntryId = id,
                ErrorMessage = message,
                Stage = stage,
            });
        }
    }

    // Symbol fields hold a single short value (a name, a title). Models sometimes wrap the
    // answer in quotes or add a trailing explanation line - keep only the value itself.
    internal static string ToSingleLine(string promptResult)
    {
        var line = promptResult
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;

        if (line.Length >= 2 && (line[0], line[^1]) is ('"', '"') or ('\'', '\'') or ('\u201C', '\u201D') or ('\u2018', '\u2019'))
        {
            line = line[1..^1].Trim();
        }

        return line;
    }

    internal static bool UsesNearbyCarParks(CuteContentGenerate cuteContentGenerateEntry) =>
        cuteContentGenerateEntry.Prompt?.Contains("cute.nearby_car_parks", StringComparison.Ordinal) == true;

    internal static bool UsesNearbyFacilities(CuteContentGenerate cuteContentGenerateEntry) =>
        cuteContentGenerateEntry.Prompt?.Contains("cute.nearby_facilities", StringComparison.Ordinal) == true;

    private JObject HydrateNearbyCarParks(JToken modelResult, JObject entry)
    {
        var (lat, lon) = GetEntryLatLon(entry, "car park");

        return CuteFunctions.BuildNearbyCarParksField(modelResult, lat, lon);
    }

    private JObject HydrateNearestFacilities(JToken modelResult, JObject entry)
    {
        var (lat, lon) = GetEntryLatLon(entry, "facilities");

        return CuteFunctions.BuildNearestFacilitiesField(modelResult, lat, lon);
    }

    private (double Lat, double Lon) GetEntryLatLon(JObject entry, string jobName)
    {
        var lat = entry.SelectToken("latLon.lat")?.Value<double?>();
        var lon = entry.SelectToken("latLon.lon")?.Value<double?>();

        if (lat is null || lon is null)
        {
            throw new CliException($"The {jobName} job needs the query to return 'latLon {{ lat lon }}' for each entry.");
        }

        // Batch results can be processed in a later run, before any prompt has been rendered.
        ConfigureGoogleApiKey();

        return (lat.Value, lon.Value);
    }

    // Models sometimes wrap JSON in a ```json ... ``` block - keep only what's inside.
    internal static string StripCodeFence(string promptResult)
    {
        var text = promptResult.Trim();

        if (!text.StartsWith("```", StringComparison.Ordinal)) return text;

        var firstLineEnd = text.IndexOf('\n');

        if (firstLineEnd < 0) return text.Trim('`').Trim();

        text = text[(firstLineEnd + 1)..].TrimEnd();

        if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];

        return text.Trim();
    }

    private static JToken? ToObject(string promptResult, DisplayActions displayActions)
    {
        try
        {
            return JsonConvert.DeserializeObject<JToken>(StripCodeFence(promptResult));
        }
        catch (Exception ex)
        {
            displayActions.DisplayBlankLine?.Invoke();
            displayActions.DisplayRuler?.Invoke();
            displayActions.DisplayAlert?.Invoke(ex.Message);
            displayActions.DisplayBlankLine?.Invoke();
            DisplayLines(promptResult, displayActions.DisplayAlert);
            displayActions.DisplayRuler?.Invoke();
            displayActions.DisplayBlankLine?.Invoke();
        }
        return null;
    }

    private static JArray ToArray(string promptResult, Schema items, string fieldId, Field fieldDefinition)
    {
        return items.Type switch
        {
            "Symbol" or "Text" => ToFormattedStringArray(promptResult),
            "Object" => ToFormattedStringArray(promptResult),
            _ => throw new CliException($"Field '{fieldId}' is of type '{fieldDefinition.Type}' which can't store prompt results."),
        };
    }

    private static JArray ToFormattedStringArray(string promptResult)
    {
        var elements = promptResult
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim([' ', '\n', '\r', '-']));

        return new JArray(elements);
    }

    private static JObject ToRichText(string promptResult)
    {
        return new JObject()
        {
            ["nodeType"] = "document",
            ["data"] = new JObject(),
            ["content"] = new JArray()
                {
                    new JObject()
                    {
                        ["nodeType"] = "paragraph",
                        ["content"] = new JArray()
                        {
                            new JObject()
                            {
                                ["nodeType"] = "text",
                                ["value"] = promptResult,
                                ["marks"] = new JArray()
                            }
                        }
                    }
                }
        };
    }

    /// <summary>
    /// Azure OpenAI's content filter sometimes blocks harmless prompts (for example place data near a centre).
    /// When that happens and the cuteContentGenerate entry has a fallbackModel, the same prompt is retried
    /// once on that model (pick one that is not behind the Azure filter, e.g. a Claude model).
    /// </summary>
    private async Task<string> SendPromptWithContentFilterFallback(ChatClient chatClient, ChatCompletionOptions chatCompletionOptions,
        string systemMessage, string prompt, CuteContentGenerate cuteContentGenerateEntry, DisplayActions? displayActions)
    {
        try
        {
            return await SendPromptToModel(chatClient, chatCompletionOptions, systemMessage, prompt);
        }
        catch (Exception ex) when (IsContentFilterError(ex))
        {
            var fallbackModel = cuteContentGenerateEntry.FallbackModel?.Trim();

            if (string.IsNullOrEmpty(fallbackModel))
            {
                throw;
            }

            displayActions?.DisplayAlert?.Invoke($"Content filter blocked the prompt - retrying once on {fallbackModel}");

            // Claude rejects temperature and top_p together, so the retry only carries the token limit and temperature.
            var fallbackOptions = new ChatCompletionOptions();
            if (cuteContentGenerateEntry.MaxTokenLimit.HasValue)
            {
                fallbackOptions.MaxOutputTokenCount = cuteContentGenerateEntry.MaxTokenLimit;
            }
            if (cuteContentGenerateEntry.Temperature.HasValue)
            {
                fallbackOptions.Temperature = (float)cuteContentGenerateEntry.Temperature;
            }

            var fallbackClient = CreateChatClient(fallbackModel);
            return await SendPromptToModel(fallbackClient, fallbackOptions, systemMessage, prompt);
        }
    }

    internal static bool IsContentFilterError(Exception ex)
    {
        var message = ex.ToString();
        return message.Contains("ContentPolicyViolation", StringComparison.OrdinalIgnoreCase)
            || message.Contains("content management policy", StringComparison.OrdinalIgnoreCase)
            || message.Contains("content_filter", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> SendPromptToModel(ChatClient chatClient, ChatCompletionOptions chatCompletionOptions, string systemMessage, string prompt)
    {
        List<ChatMessage> messages = [
                new SystemChatMessage(systemMessage),
                new UserChatMessage(prompt),
        ];

        var sb = new StringBuilder();

        var delay = 0;

        await foreach (var part in chatClient.CompleteChatStreamingAsync(messages, chatCompletionOptions))
        {
            if (part == null || part.ToString() == null) continue;

            foreach (var token in part.ContentUpdate)
            {
                sb.Append(token.Text);
                if (delay > 0)
                {
                    Console.Write(token.Text);
                    await Task.Delay(delay);
                }
            }
        }

        return sb.ToString();
    }

    private void ConfigureGoogleApiKey()
    {
        if (_appSettings.TryGetValue("Cute__GoogleApiKey", out var googleApiKey) && !string.IsNullOrWhiteSpace(googleApiKey))
        {
            CuteFunctions.GoogleApiKey = googleApiKey;
        }
    }

    private ScriptObject CreateScriptObject()
    {
        ScriptObject? scriptObject = [];

        CuteFunctions.ContentfulConnection = _contentfulConnection;

        ConfigureGoogleApiKey();

        scriptObject.SetValue("cute", new CuteFunctions(), true);

        scriptObject.SetValue("config", _appSettings, true);

        return scriptObject;
    }

    private ChatClient CreateChatClient(string? deploymentName = null, DisplayActions? displayActions = null)
    {
        var options = _azureOpenAiOptionsProvider.GetAzureOpenAIClientOptions();

        if (deploymentName == null)
        {
            deploymentName = options.DeploymentName;
            displayActions?.DisplayFormatted?.Invoke($"Model deployment: {deploymentName}");
            displayActions?.DisplayBlankLine?.Invoke();
        }

        AzureOpenAIClient client = new(
            new Uri(options.Endpoint),
            new ApiKeyCredential(options.ApiKey)
        );

        return client.GetChatClient(deploymentName);
    }

    private IAsyncEnumerable<JObject> GetQueryData(CuteContentGenerate cuteContentGenerateEntry, string? searchKey = null)
    {
        // Add the target field to the query if it doesn't exist...
        var query = GraphQLUtilities.EnsureFieldExistsOrAdd(cuteContentGenerateEntry.CuteDataQueryEntry.Query,
            cuteContentGenerateEntry.PromptOutputContentField, searchKey);

        return _contentfulConnection.GraphQL.GetDataEnumerable(
            query,
            cuteContentGenerateEntry.CuteDataQueryEntry.JsonSelector,
            cuteContentGenerateEntry.Locale ?? _contentLocales?.DefaultLocale ?? "en",
            preview: true);
    }

    private static string RenderTemplate(ScriptObject scriptObject, Template template)
    {
        return template.Render(scriptObject, memberRenamer: member => member.Name.ToCamelCase());
    }

    private List<string> GetProcessedLocales(CuteContentGenerateLocalized cuteContentGenerateLocalized, DisplayActions displayActions)
    {
        var nonNullPromptKeys = cuteContentGenerateLocalized.Prompt.Keys.Where(k => !string.IsNullOrWhiteSpace(cuteContentGenerateLocalized.Prompt[k])).ToList();
        var nonNullSystemMessageKeys = cuteContentGenerateLocalized.SystemMessage.Keys.Where(k => !string.IsNullOrWhiteSpace(cuteContentGenerateLocalized.SystemMessage[k])).ToList();

        var commonLocales = nonNullSystemMessageKeys.Intersect(nonNullPromptKeys).ToList();
        var incompleteLocales = nonNullSystemMessageKeys.Union(nonNullPromptKeys).Except(commonLocales).ToList();

        if (incompleteLocales.Count > 0)
        {
            displayActions.DisplayAlert?.Invoke($"cuteContentGenerate entry with the key '{cuteContentGenerateLocalized.Key.Values.FirstOrDefault()}' is missing either 'SystemMessage' or 'Prompt' for the following locales '{string.Join("', '", incompleteLocales)}'. These locales will be ignored during data generation.");
        }

        return commonLocales;
    }

    private (string EntryKey, string EntryTitle, string EntryId) ExtractEntryInfoFromCustomId(string customId)
    {
        // CustomId format: "{cuteContentGenerateEntry.Sys.Id}|{entry.SelectToken("sys.id")}"
        var parts = customId.Split('|');
        var entryId = parts.Length > 1 ? parts[1] : "(unknown entry id)";
        return ("(batch entry)", "(batch entry)", entryId);
    }

    private void ReportFailures(DisplayActions displayActions)
    {
        if (_failures.Count == 0) return;

        displayActions.DisplayRuler?.Invoke();
        displayActions.DisplayBlankLine?.Invoke();
        displayActions.DisplayAlert?.Invoke($"⚠️  Generation completed with {_failures.Count} failure(s):");
        displayActions.DisplayBlankLine?.Invoke();

        foreach (var failure in _failures)
        {
            displayActions.DisplayFormatted?.Invoke($"Entry: [{failure.EntryKey}] - {failure.EntryTitle}");
            displayActions.DisplayFormatted?.Invoke($"Stage: {failure.Stage}");
            displayActions.DisplayAlert?.Invoke($"Error: {failure.ErrorMessage}");
            if (failure.Exception != null)
            {
                displayActions.DisplayDim?.Invoke($"Details: {failure.Exception.GetType().Name}");
                // The short message hides the cause (e.g. which content-filter category fired), so show it in full here.
                if (failure.Exception.Message.Length > failure.ErrorMessage.Length - 3)
                {
                    DisplayLines(failure.Exception.Message, displayActions.DisplayDim);
                }
            }
            displayActions.DisplayBlankLine?.Invoke();
        }

        displayActions.DisplayRuler?.Invoke();
    }

    private class GenerateJob
    {
        public string EntryKey { get; init; } = default!;
        public string EntryTitle { get; init; } = default!;
        public string SystemMessage { get; init; } = default!;
        public string Prompt { get; init; } = default!;
        public JObject Entry { get; init; } = default!;
        public Task<string> GenerateTask { get; internal set; } = default!;
        public Task UpdateTask { get; internal set; } = default!;
    }
}
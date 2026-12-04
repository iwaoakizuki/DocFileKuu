namespace DocFileKuuMCP.Ai;

internal sealed class AiOperationException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
}

internal sealed record ExistingCategorySummary(string Id, string Name, string Definition);
internal sealed record ExistingRelationSummary(string Id, string Name, string ExpectedValueType);
internal sealed record ExistingDocBrief(string Id, string Heading, string Summary);

internal sealed record AiClassificationProposal(
    string CategoryName,
    string CategoryDefinition,
    string RelationName,
    string ValueType,
    string? DisplayValue = null,
    double? NumericValue = null,
    string? DateIso = null,
    string? MonthDay = null,
    string? DatePrecision = null,
    string? Currency = null);

internal sealed record AiGeneralLinkProposal(
    string TargetDocumentId,
    string LinkType,
    string Rationale);

internal sealed record AiDocumentAnalysisRequest(
    string FileName,
    string Extension,
    long FileSize,
    string ExtractedKind,
    string ExtractedText,
    bool IsLikelyDocumentByFormat,
    IReadOnlyList<ExistingCategorySummary> ExistingCategories,
    IReadOnlyList<ExistingRelationSummary> ExistingRelations,
    IReadOnlyList<string> BannedCategoryNames,
    IReadOnlyList<ExistingDocBrief> RecentDocuments);

internal sealed record AiDocumentAnalysisResponse(
    bool IsDocument,
    string ProposedBaseFileName,
    string Heading,
    string Summary,
    List<AiClassificationProposal> Classifications,
    List<AiGeneralLinkProposal> GeneralLinks);

internal sealed record AiSearchFilterProposal(
    string Label,
    string? CategoryName = null,
    string? RelationName = null,
    string? ValueText = null,
    double? MinNumber = null,
    double? MaxNumber = null,
    string? DateFromIso = null,
    string? DateToIso = null,
    string? MonthDay = null);

internal sealed record AiSuggestedChipProposal(
    string Label,
    string? CategoryName = null,
    string? RelationName = null,
    string? ValueText = null,
    string? TimePreset = null);

internal sealed record AiSearchInterpretationRequest(
    string NaturalLanguageQuery,
    IReadOnlyList<string> CurrentFilterLabels,
    IReadOnlyList<ExistingCategorySummary> ExistingCategories,
    IReadOnlyList<ExistingRelationSummary> ExistingRelations,
    string CurrentLocalDateIso);

internal sealed record AiSearchInterpretationResponse(
    List<AiSearchFilterProposal> MatchedFilters,
    List<string> FullTextKeywords,
    string? TimeFromIso,
    string? TimeToIso,
    List<AiSuggestedChipProposal> ExtraSuggestedOptions);

internal interface IAiProvider
{
    string ProviderName { get; }
    bool IsConfigured { get; }
    Task<AiDocumentAnalysisResponse> AnalyzeDocumentAsync(AiDocumentAnalysisRequest request, CancellationToken cancellationToken);
    Task<AiSearchInterpretationResponse> InterpretSearchAsync(AiSearchInterpretationRequest request, CancellationToken cancellationToken);
}

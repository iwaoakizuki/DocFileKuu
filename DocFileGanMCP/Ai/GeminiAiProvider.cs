using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocFileKuu.Integration;
using DocFileKuuMCP.Configuration;

namespace DocFileKuuMCP.Ai;

internal sealed class GeminiAiProvider : IAiProvider
{
    private const int MaxPromptDocumentChars = 28_000;
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(55)
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AppSettingsStore settings;

    public GeminiAiProvider(AppSettingsStore settings)
    {
        this.settings = settings;
    }

    public string ProviderName => "gemini";
    public bool IsConfigured => settings.HasApiKey;

    public async Task<AiDocumentAnalysisResponse> AnalyzeDocumentAsync(
        AiDocumentAnalysisRequest request,
        CancellationToken cancellationToken)
    {
        var apiKey = settings.GetDecryptedApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new AiOperationException("AI_NOT_CONFIGURED", UiText.Get("AiNotConfigured"));

        var excerpt = request.ExtractedText.Length <= MaxPromptDocumentChars
            ? request.ExtractedText
            : request.ExtractedText[..MaxPromptDocumentChars];

        var categoriesText = request.ExistingCategories.Count == 0
            ? "(まだ登録カテゴリなし)"
            : string.Join(", ", request.ExistingCategories.Take(120).Select(c => c.Name));
        var relationsText = request.ExistingRelations.Count == 0
            ? "一種である, から来た, へ送った, 受け取った, 文書の日付である, 金額である, 示す, 催促する, である"
            : string.Join(", ", request.ExistingRelations.Select(r => $"{r.Name}({r.ExpectedValueType})"));
        var bannedText = request.BannedCategoryNames.Count == 0
            ? "(なし)"
            : string.Join(", ", request.BannedCategoryNames);
        var docsText = request.RecentDocuments.Count == 0
            ? "(なし)"
            : string.Join("\n", request.RecentDocuments.Take(25).Select(d => $"- {d.Id}: {d.Heading} / {d.Summary}"));

        var prompt = $$"""
            あなたは日本語の個人用文書管理システム「DocFileKuu」のAI解析エンジンです。
            与えられたファイル情報と抽出テキストから、厳密に指定されたJSON形式のみで解析結果を出力してください。

            【厳守ルール】
            1. 文書/非文書判定(isDocument):
               - 抽出種別が non_document_binary の画像・CAD・音声・動画・ZIP等や、文字情報の無い画像PDF(pdf_image_only)は false にしてください。
               - 読めるテキストがある文書(.txt, .md, .csv, .docx, .xlsx, .pptx, テキスト.pdf等)は true にしてください。
            2. 正式ファイル名(proposedBaseFileName)・見出し(heading)・要約(summary):
               - 日本語で分かりやすく簡潔に作成してください。proposedBaseFileNameに拡張子やOS禁止文字(\ / : * ? " < > |)を含めないでください。
            3. 単階層分類(classifications):
               - カテゴリに親子階層はありません。例えば請求書なら「請求書」「事務書類」「書類」のように広さの異なる複数の独立カテゴリを直接付与してください。
               - デジタルファイルに対して、物理媒体が紙である根拠がない限り「紙」カテゴリを絶対に付けないでください。
               - 人間が禁止したカテゴリ（禁止リスト: {{bannedText}}）およびその同義語は絶対に作成・使用しないでください。
               - 既存カテゴリ（{{categoriesText}}）に適切なものがあれば優先して同じ名称を再利用し、不足する場合のみ自然な日本語のカテゴリ名を作成してください。
               - 各分類は必ず (categoryName, categoryDefinition, relationName, valueType) の組にします。既存関係型（{{relationsText}}）を優先再利用してください。
               - 同一文書・同一カテゴリでも関係が異なれば複数出力して構いません（例: categoryName="会社", relationName="から来た", valueType="text", displayValue="A社" と categoryName="会社", relationName="へ送った", valueType="text", displayValue="B社"）。
               - 日付で年が書かれていない場合（例:「3月22日」）は年を捏造せず valueType="month_day", monthDay="03-22", datePrecision="month_day", displayValue="3月22日" にしてください。完全な年月日がある場合は valueType="date", dateIso="YYYY-MM-DD", datePrecision="day" にしてください。
               - 金額は valueType="money", numericValue=数値(例: 3200), currency="JPY", displayValue="3200円" にしてください。値が不要な関係（例:「一種である」）は valueType="none" にしてください。
            4. 一般リンク(generalLinks):
               - 既存文書一覧の中に明確な根拠・発展・参照関係がある文書がある場合のみ targetDocumentId, linkType, rationale を出力してください（なければ空配列）。

            【既存文書一覧】
            {{docsText}}

            【対象ファイル情報】
            ファイル名: {{request.FileName}}
            拡張子: {{request.Extension}}
            サイズ(bytes): {{request.FileSize}}
            抽出種別: {{request.ExtractedKind}} (形式上の文書候補: {{request.IsLikelyDocumentByFormat}})

            【抽出テキスト】
            {{excerpt}}

            【出力JSONスキーマ】
            {
              "isDocument": boolean,
              "proposedBaseFileName": "string",
              "heading": "string",
              "summary": "string",
              "classifications": [
                {
                  "categoryName": "string",
                  "categoryDefinition": "string",
                  "relationName": "string",
                  "valueType": "none | text | number | money | date | month_day",
                  "displayValue": "string or null",
                  "numericValue": number or null,
                  "dateIso": "YYYY-MM-DD or null",
                  "monthDay": "MM-DD or null",
                  "datePrecision": "day | month_day | none",
                  "currency": "JPY or null"
                }
              ],
              "generalLinks": [
                {
                  "targetDocumentId": "string",
                  "linkType": "string",
                  "rationale": "string"
                }
              ]
            }
            """;

        var rawJson = await SendGeminiJsonRequestAsync(apiKey, prompt, cancellationToken);
        try
        {
            var parsed = JsonSerializer.Deserialize<AiDocumentAnalysisResponse>(CleanJsonText(rawJson), JsonOpts);
            if (parsed is null)
                throw new AiOperationException("AI_INVALID_RESPONSE", UiText.Get("AiRequestFailed"));
            return parsed with
            {
                Classifications = parsed.Classifications ?? [],
                GeneralLinks = parsed.GeneralLinks ?? []
            };
        }
        catch (JsonException ex)
        {
            throw new AiOperationException("AI_INVALID_RESPONSE", UiText.Get("AiRequestFailed"), ex);
        }
    }

    public async Task<AiSearchInterpretationResponse> InterpretSearchAsync(
        AiSearchInterpretationRequest request,
        CancellationToken cancellationToken)
    {
        var apiKey = settings.GetDecryptedApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new AiOperationException("AI_NOT_CONFIGURED", UiText.Get("AiNotConfigured"));

        var categoriesText = request.ExistingCategories.Count == 0
            ? "(なし)"
            : string.Join(", ", request.ExistingCategories.Select(c => c.Name));
        var relationsText = request.ExistingRelations.Count == 0
            ? "(なし)"
            : string.Join(", ", request.ExistingRelations.Select(r => r.Name));
        var currentFilters = request.CurrentFilterLabels.Count == 0
            ? "(なし)"
            : string.Join(", ", request.CurrentFilterLabels);

        var prompt = $$"""
            あなたは日本語の文書管理システム「DocFileKuu」の統一検索クエリ解釈エンジンです。
            現在の日付は {{request.CurrentLocalDateIso}} です。
            ユーザーの自然言語入力を解釈し、既存の単階層カテゴリ・関係型・日付/金額条件・全文検索キーワード、および次に画面へ並べる自然な選択肢ラベルをJSONのみで返してください。

            【重要な検索原則】
            - 既存カテゴリ一覧（{{categoriesText}}）に一致する概念があるときのみ matchedFilters の categoryName に指定してください。存在しないカテゴリ名を厳密AND条件の matchedFilters に入れないでください（人名や固有名詞、広い曖昧語は fullTextKeywords に入れてください）。
            - 「会社から来た」のようにカテゴリと関係の両方が明確で、既存関係型一覧（{{relationsText}}）に対応する関係がある場合は、同一フィルタ要素に categoryName と relationName を両方入れてください。
            - 「3000円以上」などの金額条件があれば minNumber / maxNumber を設定してください。「3月22日」のような年なし日付は monthDay="03-22"、「去年」「2026年11月」のような期間があれば timeFromIso / timeToIso (YYYY-MM-DD) を設定してください。
            - extraSuggestedOptions には、ユーザーが次にクリックして絞り込みやすい自然な短い日本語表現（最大6個。「合成カテゴリ」等の専門用語は禁止）を提案してください。

            【現在選択済みの条件】
            {{currentFilters}}

            【ユーザーの入力】
            {{request.NaturalLanguageQuery}}

            【出力JSONスキーマ】
            {
              "matchedFilters": [
                {
                  "label": "string",
                  "categoryName": "string or null",
                  "relationName": "string or null",
                  "valueText": "string or null",
                  "minNumber": number or null,
                  "maxNumber": number or null,
                  "dateFromIso": "YYYY-MM-DD or null",
                  "dateToIso": "YYYY-MM-DD or null",
                  "monthDay": "MM-DD or null"
                }
              ],
              "fullTextKeywords": ["string"],
              "timeFromIso": "YYYY-MM-DD or null",
              "timeToIso": "YYYY-MM-DD or null",
              "extraSuggestedOptions": [
                {
                  "label": "string",
                  "categoryName": "string or null",
                  "relationName": "string or null",
                  "valueText": "string or null",
                  "timePreset": "recent | slightly_ago | null"
                }
              ]
            }
            """;

        var rawJson = await SendGeminiJsonRequestAsync(apiKey, prompt, cancellationToken);
        try
        {
            var parsed = JsonSerializer.Deserialize<AiSearchInterpretationResponse>(CleanJsonText(rawJson), JsonOpts);
            if (parsed is null)
                throw new AiOperationException("AI_INVALID_RESPONSE", UiText.Get("AiRequestFailed"));
            return parsed with
            {
                MatchedFilters = parsed.MatchedFilters ?? [],
                FullTextKeywords = parsed.FullTextKeywords ?? [],
                ExtraSuggestedOptions = parsed.ExtraSuggestedOptions ?? []
            };
        }
        catch (JsonException ex)
        {
            throw new AiOperationException("AI_INVALID_RESPONSE", UiText.Get("AiRequestFailed"), ex);
        }
    }

    private async Task<string> SendGeminiJsonRequestAsync(string apiKey, string prompt, CancellationToken cancellationToken)
    {
        var model = settings.GeminiModel;
        var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        var payload = new JsonObject
        {
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = prompt }
                    }
                }
            },
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = 0.1,
                ["responseMimeType"] = "application/json"
            }
        };

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            // Never place the API key in the URL; send strictly via header.
            req.Headers.Add("x-goog-api-key", apiKey);

            HttpResponseMessage resp;
            try
            {
                resp = await Http.SendAsync(req, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (attempt == 0 && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(1200, cancellationToken);
                    continue;
                }
                throw new AiOperationException("AI_OFFLINE_OR_FAILED", UiText.Get("AiOfflineOrFailed"), ex);
            }

            using (resp)
            {
                var body = await resp.Content.ReadAsStringAsync(cancellationToken);
                if (!resp.IsSuccessStatusCode)
                {
                    var status = (int)resp.StatusCode;
                    if (attempt == 0 && status is 429 or 500 or 502 or 503 or 504)
                    {
                        await Task.Delay(1500, cancellationToken);
                        continue;
                    }
                    throw new AiOperationException("AI_OFFLINE_OR_FAILED", $"{UiText.Get("AiOfflineOrFailed")} (HTTP {status})");
                }

                var root = JsonNode.Parse(body);
                var text = root?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(text))
                    throw new AiOperationException("AI_INVALID_RESPONSE", UiText.Get("AiRequestFailed"));
                return text;
            }
        }
        throw new AiOperationException("AI_OFFLINE_OR_FAILED", UiText.Get("AiOfflineOrFailed"));
    }

    private static string CleanJsonText(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = trimmed.IndexOf('\n');
            if (firstNewLine >= 0) trimmed = trimmed[(firstNewLine + 1)..];
            if (trimmed.EndsWith("```", StringComparison.Ordinal))
                trimmed = trimmed[..^3];
        }
        return trimmed.Trim();
    }
}

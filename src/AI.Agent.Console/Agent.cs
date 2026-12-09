using Microsoft.Extensions.AI;
using Microsoft.ML.Tokenizers;
using ModelContextProtocol.Protocol;
using OpenAI.Chat;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Nodes;
using static System.Net.Mime.MediaTypeNames;

namespace AI.Agent.ConsoleApp
{
    public class AgentResult
    {
        public string Output { get; set; }
        public ExecutionContext Context { get; set; }
        public AgentResult(string op, ExecutionContext executionContext)
        {
            Output = op;
            Context = executionContext;
        }
    }
    public class Agent
    {
        private Dictionary<string, string> TOOLCALL_COMPACTION_RULES = new Dictionary<string, string>
        {
            { "create_file", "[Content saved to file]" }
        };
        private Dictionary<string, string> TOOLRESULT_COMPACTION_RULES = new Dictionary<string, string>
        {
            { "read_file", "File content from {file_path}. Re-read if needed." },
            { "search_web", "Search results processed. Query: {query}. Re-search if needed." },
            { "tavily_search", "Search results processed. Query: {query}. Re-search if needed." }
        };
        private const string SummarizationPrompt =
            "Summarize the earlier work so the assistant can continue the task. " +
            "Keep decisions, file paths, tool results, errors, and open questions. " +
            "Drop repeated output and chatter.\n\nHistory:\n{history}";
        private readonly LlmClient _client ;
        private readonly string _instructions ;
        private readonly List<BaseTool> _tools;
        private readonly int _maxRetries;
        private readonly string _name;
        private readonly BaseSessionManager _baseSessionManager;
        private readonly List<Func<ExecutionContext, LlmRequest, Task<LlmResponse?>>>? _beforeLLMCallbacks;
        private readonly Type _outputType;
        private string OutputToolName = "";
        public Agent(LlmClient client,
                     /*List<Func<ExecutionContext, LlmRequest, Task<LlmResponse?>>>? beforeLLMCallbacks = null,*/

                     string? instructions = null,
                     List<BaseTool>? tools = null,
                     int maxRetries = 3,
                     string name = "Agent",
                     Type? outputType = null,
                     BaseSessionManager? sessionManager = null)
        {
            _client = client;
            _instructions = instructions ?? "";
            _outputType = outputType ?? typeof(string);
            _tools = this.SetupTools(tools);
            _maxRetries = maxRetries;
            _name = name;
            _baseSessionManager = sessionManager ?? new InMemorySessionManager();

            //_beforeLLMCallbacks = beforeLLMCallbacks;
        }
        public async Task<string> AskAsync(string question, CancellationToken cancellationToken = default)
        {
            var request = new LlmRequest
            {
                Instructions = new List<string> { _instructions },
                Contents = new List<IContentItem>
                {
                    new Message
                    {
                        Role = Role.User,
                        Content = question
                    }
                },
                Tools = _tools
            };
            for (int attempt = 0; attempt < _maxRetries; attempt++)
            {
                try
                {
                    var response = await _client.GenerateAsync(request, cancellationToken);
                    if (response.Content.Count > 0 && response.Content[0] is Message message)
                    {
                        return message.Content ?? "";
                    }
                }
                catch (Exception ex)
                {
                    if (attempt == _maxRetries - 1)
                    {
                        throw;
                    }
                    // Optionally log the exception or handle it as needed
                }
            }
            throw new InvalidOperationException("Failed to get a valid response from the LLM after multiple attempts.");
        }
        
        public async Task<AgentResult> Run(string userPrompt,string? sessionId = null, ExecutionContext executionContext = null)
        {
            Session? session = null;
            if (!string.IsNullOrEmpty(sessionId))
            {
                session = await _baseSessionManager.GetOrCreate(sessionId);
            }
            executionContext = executionContext ?? new ExecutionContext() { Session = session, SessionManager = _baseSessionManager };

            var userEvent = new Event()
            {
                ExecutionId = executionContext.ExecutionId,
                Author = _name,
                Content = new List<IContentItem>() { new Message() { Content = userPrompt, Role = Role.User } }
            };
            executionContext.AddEvent(userEvent);
            while(executionContext.FinalResult == null && executionContext.CurrentStep < _maxRetries)
            {
                await Step(executionContext);
                var lastEvent = executionContext.Events.Last();
                if (IsFinalResponse(lastEvent))
                {
                    return new AgentResult(ExtractFinalResult(lastEvent), executionContext);
                }
            }
            if (session != null)
            {
                await _baseSessionManager.Save(session);
            }
            return new AgentResult(string.Empty, executionContext);
        }

        private List<BaseTool> SetupTools(List<BaseTool>? tools)
        {
            if(_outputType == typeof(string))
            {
                return tools ?? new List<BaseTool>();
            }
            else
            {
                var outputTool = new FunctionTool(
                    func: (string input) => JsonSerializer.Deserialize(input, _outputType),
                    name: "OutputParser",
                    description: $"Parses the final output into {_outputType.Name} object."
                );
                List<BaseTool> collection = tools ?? new List<BaseTool>();
                var allTools = new List<BaseTool>(collection);
                allTools.Add(outputTool);
                OutputToolName = outputTool.Name;   
                return allTools;
            }
        }
        

        private static void ApplySlidingWindow(ExecutionContext context, LlmRequest request, int windowSize = 20)
        {
            List<IContentItem> contents = request.Contents;

            int? userMessageIndex = null;
            for (int i = 0; i < contents.Count; i++)
            {
                if (contents[i] is Message message && message.Role == Role.User)
                {
                    userMessageIndex = i;
                    break;
                }
            }

            if (userMessageIndex is null)
            {
                return;
            }

            int preservedCount = userMessageIndex.Value + 1;
            List<IContentItem> preserved = contents.GetRange(0, preservedCount);
            List<IContentItem> remaining = contents.GetRange(preservedCount, contents.Count - preservedCount);
            if (remaining.Count > windowSize)
            {
                remaining = remaining.GetRange(remaining.Count - windowSize, windowSize);
            }

            preserved.AddRange(remaining);
            request.Contents = preserved;
        }

        // Compress tool calls and results into short reference text.
        private void ApplyCompaction(ExecutionContext context, LlmRequest request)
        {
            Dictionary<string, Dictionary<string, object>> toolCallArgs = new();
            List<IContentItem> compacted = new();

            foreach (IContentItem item in request.Contents)
            {
                if (item is ToolCall toolCall)
                {
                    if (!string.IsNullOrEmpty(toolCall.ToolCallId))
                    {
                        toolCallArgs[toolCall.ToolCallId] = toolCall.Arguments ?? new Dictionary<string, object>();
                    }

                    if (toolCall.Name is not null && TOOLCALL_COMPACTION_RULES.TryGetValue(toolCall.Name, out string? replacement))
                    {
                        Dictionary<string, object> compressedArgs = new();
                        if (toolCall.Arguments is not null)
                        {
                            foreach (KeyValuePair<string, object> argument in toolCall.Arguments)
                            {
                                compressedArgs[argument.Key] = argument.Key == "content"
                                    ? replacement
                                    : argument.Value;
                            }
                        }

                        compacted.Add(new ToolCall
                        {
                            ToolCallId = toolCall.ToolCallId,
                            Name = toolCall.Name,
                            Arguments = compressedArgs
                        });
                    }
                    else
                    {
                        compacted.Add(item);
                    }
                }
                else if (item is ToolResult toolResult)
                {
                    if (toolResult.Name is not null && TOOLRESULT_COMPACTION_RULES.TryGetValue(toolResult.Name, out string? template))
                    {
                        Dictionary<string, object> args = new();
                        if (!string.IsNullOrEmpty(toolResult.ToolCallId)
                            && toolCallArgs.TryGetValue(toolResult.ToolCallId, out Dictionary<string, object>? saved))
                        {
                            args = saved;
                        }

                        string filePath = ArgumentValue(args, "file_path", ArgumentValue(args, "path", "unknown"));
                        string query = ArgumentValue(args, "query", "unknown");
                        string compressedContent = template
                            .Replace("{file_path}", filePath)
                            .Replace("{query}", query);

                        compacted.Add(new ToolResult
                        {
                            ToolCallId = toolResult.ToolCallId,
                            Name = toolResult.Name,
                            Status = toolResult.Status,
                            Content = new List<string> { compressedContent }
                        });
                    }
                    else
                    {
                        compacted.Add(item);
                    }
                }
                else
                {
                    compacted.Add(item);
                }
            }

            request.Contents = compacted;
        }

        private static string ArgumentValue(Dictionary<string, object> args, string key, string fallback)
        {
            if (!args.TryGetValue(key, out object? value) || value is null)
            {
                return fallback;
            }

            return value as string ?? value.ToString() ?? fallback;
        }

        // Replace older messages with a summary, leaving the recent tail in place.
        private static async Task ApplySummarization(
            ExecutionContext context,
            LlmRequest request,
            LlmClient llmClient,
            int keepRecent = 5)
        {
            List<IContentItem> contents = request.Contents;
            int? userIndex = null;
            for (int i = 0; i < contents.Count; i++)
            {
                if (contents[i] is Message message && message.Role == Role.User)
                {
                    userIndex = i;
                    break;
                }
            }

            if (userIndex is null)
            {
                return;
            }

            int lastSummaryIndex = userIndex.Value;
            if (context.State is not null
                && context.State.TryGetValue("last_summary_idx", out object? stored)
                && stored is int storedIndex)
            {
                lastSummaryIndex = storedIndex;
            }

            int summaryStart = lastSummaryIndex + 1;
            int summaryEnd = contents.Count - keepRecent;
            if (summaryStart < 0 || summaryEnd > contents.Count || summaryEnd <= summaryStart)
            {
                return;
            }

            List<IContentItem> preservedStart = contents.GetRange(0, summaryStart);
            List<IContentItem> preservedEnd = contents.GetRange(summaryEnd, contents.Count - summaryEnd);
            List<IContentItem> toSummarize = contents.GetRange(summaryStart, summaryEnd - summaryStart);

            string historyText = FormatHistoryForSummary(toSummarize);
            string summary = await GenerateSummary(llmClient, historyText);
            request.AppendInstructions($"[Previous work summary]\n{summary}");

            int summarizedThrough = preservedStart.Count - 1;
            preservedStart.AddRange(preservedEnd);
            request.Contents = preservedStart;

            context.State ??= new Dictionary<string, object>();
            context.State["last_summary_idx"] = summarizedThrough;
        }

        private static string FormatHistoryForSummary(List<IContentItem> items)
        {
            List<string> lines = new();
            foreach (IContentItem item in items)
            {
                if (item is Message message)
                {
                    string content = message.Content ?? "";
                    string preview = content[..Math.Min(500, content.Length)];
                    lines.Add($"[{message.Role.ToString().ToLowerInvariant()}]: {preview}...");
                }
                else if (item is ToolCall toolCall)
                {
                    string arguments = toolCall.Arguments is null
                        ? "{}"
                        : JsonSerializer.Serialize(toolCall.Arguments);
                    lines.Add($"[Tool Call]: {toolCall.Name}({arguments})");
                }
                else if (item is ToolResult toolResult)
                {
                    string preview = "";
                    if (toolResult.Content is { Count: > 0 })
                    {
                        string content = toolResult.Content[0] ?? "";
                        preview = content[..Math.Min(200, content.Length)];
                    }

                    lines.Add($"[Tool Result]: {toolResult.Name} -> {preview}...");
                }
            }

            return string.Join("\n", lines);
        }

        private static async Task<string> GenerateSummary(LlmClient llmClient, string history)
        {
            LlmRequest request = new LlmRequest
            {
                Instructions = new List<string> { SummarizationPrompt.Replace("{history}", history) },
                Contents = new List<IContentItem>
                {
                    new Message
                    {
                        Role = Role.User,
                        Content = "Please summarize."
                    }
                }
            };

            LlmResponse response = await llmClient.GenerateAsync(request);
            foreach (IContentItem item in response.Content)
            {
                if (item is Message message)
                {
                    return message.Content ?? "";
                }
            }

            return "";
        }

        private Func<ExecutionContext, LlmRequest, Task<LlmResponse?>> CreateOptimizerCallback(
            Action<ExecutionContext, LlmRequest> applyOptimization,
            int threshold = 50000)
        {
            return CreateOptimizerCallback(
                (context, request) =>
                {
                    applyOptimization(context, request);
                    return Task.CompletedTask;
                },
                threshold);
        }

        private Func<ExecutionContext, LlmRequest, Task<LlmResponse?>> CreateOptimizerCallback(
            Func<ExecutionContext, LlmRequest, Task> applyOptimization,
            int threshold = 50000)
        {
            return async (context, request) =>
            {
                int tokenCount = GetTokenCount(request);
                if (tokenCount < threshold)
                {
                    return null;
                }

                await applyOptimization(context, request);
                return null;
            };
        }

        private static readonly Tokenizer Tokenizer = TiktokenTokenizer.CreateForModel("gpt-4o");

        // Chat framing for gpt-4o: 3 tokens per message, 1 extra when a message has a name,
        // and 3 tokens that prime the assistant reply. Tool definitions add 7 per function
        // and 12 once the tool list is closed.
        private int GetTokenCount(LlmRequest llmRequest)
        {
            List<OpenAI.Chat.ChatMessage> chatMessages = LlmClient.BuildMessages(llmRequest);
            int total = 3;
            foreach (OpenAI.Chat.ChatMessage message in chatMessages)
            {
                total += 3;
                total += Tokenizer.CountTokens(RoleOf(message));
                total += CountContentTokens(message.Content);
                string? name = ParticipantNameOf(message);
                if (!string.IsNullOrEmpty(name))
                {
                    total += Tokenizer.CountTokens(name) + 1;
                }

                if (message is AssistantChatMessage assistant)
                {
                    foreach (ChatToolCall toolCall in assistant.ToolCalls)
                    {
                        total += Tokenizer.CountTokens(toolCall.Id);
                        total += Tokenizer.CountTokens(toolCall.FunctionName);
                        string arguments = toolCall.FunctionArguments?.ToString() ?? "";
                        if (arguments.Length > 0)
                        {
                            total += Tokenizer.CountTokens(arguments);
                        }
                    }
                }
                else if (message is ToolChatMessage toolMessage && !string.IsNullOrEmpty(toolMessage.ToolCallId))
                {
                    total += Tokenizer.CountTokens(toolMessage.ToolCallId);
                }
            }

            total += CountToolDefinitionTokens(llmRequest.Tools);
            if (!string.IsNullOrWhiteSpace(llmRequest.ToolChoice))
            {
                total += Tokenizer.CountTokens(llmRequest.ToolChoice);
            }

            return total;
        }

        private static int CountContentTokens(ChatMessageContent? content)
        {
            if (content is null)
            {
                return 0;
            }

            int total = 0;
            foreach (ChatMessageContentPart part in content)
            {
                string? text = part.Text ?? part.Refusal;
                if (!string.IsNullOrEmpty(text))
                {
                    total += Tokenizer.CountTokens(text);
                }
            }

            return total;
        }

        private static int CountToolDefinitionTokens(IEnumerable<BaseTool>? tools)
        {
            if (tools is null)
            {
                return 0;
            }

            int total = 0;
            bool any = false;
            foreach (BaseTool tool in tools)
            {
                if (tool.ToolDefination is null)
                {
                    continue;
                }

                using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(tool.ToolDefination));
                JsonElement root = document.RootElement;
                JsonElement function = root.TryGetProperty("function", out JsonElement functionElement)
                    ? functionElement
                    : root;
                if (function.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                any = true;
                total += 7;
                total += Tokenizer.CountTokens(FunctionHeader(function));
                total += CountParameterTokens(function);
            }

            if (any)
            {
                total += 12;
            }

            return total;
        }

        private static string FunctionHeader(JsonElement function)
        {
            string name = ReadString(function, "name");
            string description = ReadString(function, "description");
            if (description.EndsWith('.'))
            {
                description = description[..^1];
            }

            return name + ":" + description;
        }

        private static int CountParameterTokens(JsonElement function)
        {
            if (!function.TryGetProperty("parameters", out JsonElement parameters)
                || !parameters.TryGetProperty("properties", out JsonElement properties)
                || properties.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            int total = 0;
            bool any = false;
            foreach (JsonProperty property in properties.EnumerateObject())
            {
                any = true;
                total += 3;
                total += CountPropertyTokens(property.Name, property.Value);
            }

            return any ? total + 3 : 0;
        }

        private static int CountPropertyTokens(string name, JsonElement schema)
        {
            if (schema.ValueKind != JsonValueKind.Object)
            {
                return Tokenizer.CountTokens(name);
            }

            if (schema.TryGetProperty("properties", out _) || schema.TryGetProperty("items", out _))
            {
                return Tokenizer.CountTokens(name + ":" + schema.GetRawText());
            }

            string type = ReadString(schema, "type");
            string description = ReadString(schema, "description");
            if (description.EndsWith('.'))
            {
                description = description[..^1];
            }

            int total = Tokenizer.CountTokens($"{name}:{type}:{description}");
            if (schema.TryGetProperty("enum", out JsonElement enumValues) && enumValues.ValueKind == JsonValueKind.Array)
            {
                total -= 3;
                foreach (JsonElement item in enumValues.EnumerateArray())
                {
                    total += 3;
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        total += Tokenizer.CountTokens(item.GetString() ?? "");
                    }
                }
            }

            return total;
        }

        private static string ReadString(JsonElement element, string propertyName)
        {
            if (!element.TryGetProperty(propertyName, out JsonElement property))
            {
                return "";
            }

            return property.ValueKind == JsonValueKind.String ? property.GetString() ?? "" : "";
        }

        private static string RoleOf(OpenAI.Chat.ChatMessage message)
        {
            return message switch
            {
                SystemChatMessage => "system",
                UserChatMessage => "user",
                AssistantChatMessage => "assistant",
                ToolChatMessage => "tool",
                _ => "user"
            };
        }

        private static string? ParticipantNameOf(OpenAI.Chat.ChatMessage message)
        {
            return message switch
            {
                SystemChatMessage system => system.ParticipantName,
                UserChatMessage user => user.ParticipantName,
                AssistantChatMessage assistant => assistant.ParticipantName,
                _ => null
            };
        }
        private async Task Step(ExecutionContext executionContext)
        {
            var request = CreateLlmRequest(executionContext);
            var response = await Think(request);
            var evt = new Event()
            {
                ExecutionId = executionContext.ExecutionId,
                Author = this._name,
                Content = response.Content
            };
            executionContext.AddEvent(evt);
            var toolCalls = response.Content.Where(a => a.Type == ContentType.ToolCall)
                                            .Cast<ToolCall>();
            if (toolCalls.Any())
            {
                var toolRes = await Act(executionContext, toolCalls);
                executionContext.AddEvent(new Event()
                {
                    Author = _name,
                    Content = toolRes,
                    ExecutionId = executionContext.ExecutionId,
                    
                });
            }
            executionContext.IncrementStep();
        }
        private async Task<List<ToolResult>> Act(ExecutionContext context, IEnumerable<ToolCall> tools)
        {
            var toolDict = this._tools.ToDictionary(a => a.Name, a => a, StringComparer.OrdinalIgnoreCase);
            List<ToolResult> toolResults = new List<ToolResult>();
            foreach (var tool in tools)
            {
                if (!toolDict.TryGetValue(tool.Name, out var baseTool))
                {
                    toolResults.Add(new ToolResult()
                    {
                        Content = [$"Tool {tool.Name} not found."],
                        Status = Status.Error,
                        Name = tool.Name,
                        ToolCallId = tool.ToolCallId,
                    });
                }
                try
                {
                    var obj = await baseTool?.ExceuteAsync(context, tool.Arguments);
                    toolResults.Add(new ToolResult()
                    {
                        Content = [JsonSerializer.Serialize(obj)],
                        Name = tool.Name,
                        Status = Status.Success,
                        ToolCallId = tool.ToolCallId,
                    });
                }
                catch(Exception ex)
                {
                    toolResults.Add(new ToolResult()
                    {
                        Content = [ex.ToString()],
                        Name = tool.Name,
                        Status = Status.Error,
                        ToolCallId = tool.ToolCallId
                    });
                }
            }
            return toolResults;
        }
        private Task<LlmResponse> Think(LlmRequest request)
        {
            return _client.GenerateAsync(request);
        }
        private LlmRequest CreateLlmRequest(ExecutionContext executionContext)
        {
            string toolChoice = null;
            if (!string.IsNullOrEmpty(OutputToolName))
            {
                toolChoice = "Required";
            }
            else if(_tools?.Count > 0)
            {
                toolChoice = "Auto";
            }
            var request = new LlmRequest
            {
                Instructions = string.IsNullOrEmpty(_instructions) ? new List<string>() : new List<string> { _instructions },
                Contents = executionContext.Events.SelectMany(e => e.Content).ToList(),
                Tools = _tools,
                ToolChoice = toolChoice
            };
            return request;
        }
        private string ExtractFinalResult(Event @event)
        {
            if(!string.IsNullOrEmpty(OutputToolName))
            {
                var content1 = @event.Content.FirstOrDefault(a => a.Type == ContentType.ToolResult && (a as ToolResult)?.Name == OutputToolName && (a as ToolResult)?.Status == Status.Success);
                if (content1 is not null)
                {
                    return (content1 as ToolResult)?.Content?.FirstOrDefault() ?? string.Empty;
                }
                return string.Empty;
            }
            var content = @event.Content.FirstOrDefault(a => a.Type == ContentType.Message && (a as Message)?.Role == Role.Assistant);
            if(content is not null)
            {
                return (content as Message)?.Content ?? string.Empty;
            }
            return string.Empty;
        }
        private bool IsFinalResponse(Event @event)
        {
            if(!string.IsNullOrEmpty(OutputToolName))
            {
                var hasOutput = @event.Content.Any(a => a.Type == ContentType.ToolResult && (a as ToolResult)?.Name == OutputToolName && (a as ToolResult)?.Status == Status.Success);
                return hasOutput;
            }
            var hasTools = @event.Content.Any(a => a.Type == ContentType.ToolCall);
            var hasToolResult = @event.Content.Any(a => a.Type == ContentType.ToolResult);
            return !hasToolResult && !hasTools;
        }
    }
}

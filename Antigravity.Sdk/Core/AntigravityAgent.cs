using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Antigravity.Localharness;
using Antigravity.Sdk.Connections;
using Antigravity.Sdk.Hooks;
using Antigravity.Sdk.Tools;
using Antigravity.Sdk.Conversation;

namespace Antigravity.Sdk.Core;

/// <summary>
/// The primary Layer 1 developer interface for Google Antigravity.
/// Orchestrates the Agent session lifecycle, tool registration, safety policies, and conversation streams.
/// </summary>
public class AntigravityAgent : IAsyncDisposable
{
    private readonly ToolRunner _toolRunner = new();
    private readonly List<IHook> _hooks = new();
    private LocalConnection? _connection;
    private Conversation.Conversation? _conversation;
    private bool _isStarted;

    /// <summary>
    /// The Gemini API Key. If not set, falls back to the GEMINI_API_KEY environment variable.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The model to run. Defaults to "gemini-3.5-flash".
    /// </summary>
    public string ModelName { get; set; } = "gemini-3.5-flash";

    /// <summary>
    /// The directories in which the agent is allowed to run file operations.
    /// </summary>
    public List<string> Workspaces { get; } = new();

    /// <summary>
    /// Custom instructions appended to the system instructions.
    /// </summary>
    public string? SystemInstructions { get; set; }

    /// <summary>
    /// Returns the stateful Conversation session after StartAsync has been called.
    /// </summary>
    public Conversation.Conversation Conversation => _conversation ?? throw new InvalidOperationException("Agent has not been started yet. Call StartAsync() first.");

    /// <summary>
    /// Registers a custom C# method as an executable tool.
    /// The method must be decorated with [AntigravityTool].
    /// </summary>
    public void RegisterTool(Delegate methodDelegate)
    {
        _toolRunner.RegisterTool(methodDelegate);
    }

    /// <summary>
    /// Registers a custom lifecycle hook.
    /// </summary>
    public void RegisterHook(IHook hook)
    {
        if (hook == null) throw new ArgumentNullException(nameof(hook));
        _hooks.Add(hook);
    }

    /// <summary>
    /// Connects to the localharness process and prepares the conversation session.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_isStarted)
        {
            return;
        }

        string effectiveApiKey = ApiKey 
            ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY") 
            ?? throw new InvalidOperationException("A Gemini API key is required. Set the ApiKey property or the GEMINI_API_KEY environment variable.");

        // Construct HarnessConfig
        var harnessConfig = new HarnessConfig
        {
            CascadeId = Guid.NewGuid().ToString(),
            GeminiConfig = new GeminiConfig
            {
                ApiKey = effectiveApiKey,
                ModelName = ModelName,
                EnableGoogleSearch = false,
                EnableUrlContext = false
            },
            HarnessSideTools = new HarnessSideTools
            {
                Find = new FindToolConfig { Enabled = true },
                RunCommand = new RunCommandToolConfig { Enabled = true },
                Subagents = new SubagentsConfig { Enabled = false },
                UserQuestions = new UserQuestionsConfig { Enabled = true },
                FileEdit = new FileEditToolConfig { Enabled = true },
                ViewFile = new ViewFileToolConfig { Enabled = true },
                WriteToFile = new WriteToFileToolConfig { Enabled = true },
                GrepSearch = new GrepSearchToolConfig { Enabled = true },
                ListDir = new ListDirToolConfig { Enabled = true }
            }
        };

        // Populate Workspaces
        if (Workspaces.Count == 0)
        {
            Workspaces.Add(Directory.GetCurrentDirectory());
        }
        foreach (var workspace in Workspaces)
        {
            harnessConfig.Workspaces.Add(new Workspace
            {
                FilesystemWorkspace = new FilesystemWorkspace { Directory = Path.GetFullPath(workspace) }
            });
        }

        // Populate System Instructions
        if (!string.IsNullOrEmpty(SystemInstructions))
        {
            harnessConfig.SystemInstructions = new SystemInstructions
            {
                Appended = new AppendedSystemInstructions
                {
                    CustomIdentity = "Antigravity Agent",
                    AppendedSections = 
                    { 
                        new AppendedSystemInstructions.Types.Section 
                        { 
                            Title = "Custom Guidelines", 
                            Content = SystemInstructions 
                        } 
                    }
                }
            };
        }

        // Add custom C# tools
        foreach (var toolDef in _toolRunner.ToolDefinitions)
        {
            harnessConfig.Tools.Add(toolDef);
        }

        // Enforce safety policy if write/exec capabilities are active and no pre-tool hooks exist
        bool hasSafetyHook = false;
        foreach (var hook in _hooks)
        {
            if (hook is IPreToolHook || hook is SafetyPolicy)
            {
                hasSafetyHook = true;
                break;
            }
        }
        if (!hasSafetyHook)
        {
            // Default safe policy: allow all helper tools, but require manual confirmation/deny run_command
            var defaultPolicy = new SafetyPolicy()
                .Allow("*")
                .Deny("run_command");
            _hooks.Add(defaultPolicy);
        }

        // Boot Connection & Session
        _connection = new LocalConnection(harnessConfig);
        await _connection.ConnectAsync(cancellationToken);

        _conversation = new Conversation.Conversation(_connection, _toolRunner, _hooks);
        _isStarted = true;
    }

    /// <summary>
    /// Helper method to submit a prompt turn to the Agent. Starts the agent if not already running.
    /// </summary>
    public async Task<ChatResponse> ChatAsync(string message, CancellationToken cancellationToken = default)
    {
        if (!_isStarted)
        {
            await StartAsync(cancellationToken);
        }
        return await _conversation!.ChatAsync(message, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection != null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
        _isStarted = false;
        GC.SuppressFinalize(this);
    }
}

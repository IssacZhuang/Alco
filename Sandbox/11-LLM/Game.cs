using System;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Alco;
using Alco.Engine;
using Alco.Graphics;
using Alco.ImGUI;
using Alco.AgentControlProtocol;
using Alco.LLM;
using Alco.Rendering;

namespace _11_LLM;

/// <summary>
/// Sandbox 11: LLM System demonstration.
/// </summary>
public class Game : GameEngine
{
    /// <summary>Persisted LLM connection settings for the sandbox.</summary>
    public class SandboxPreference
    {
        /// <summary>Identifier of the language model to use.</summary>
        public string ModelId { get; set; } = "gpt-4o";
        /// <summary>API key used to authenticate requests.</summary>
        public string ApiKey { get; set; } = "";
        /// <summary>Optional organization identifier for requests.</summary>
        public string OrgId { get; set; } = "";
        /// <summary>Optional custom endpoint URI overriding the default provider endpoint.</summary>
        public string CustomUri { get; set; } = "";
    }

    private const string CubeShaderSource = """
        #language slang 2025
        module LlmSandboxCube;

        import Core;

        [GPURoot]
        public struct CubeRoot
        {
            public float4x4 ViewProjection;
            public float4x4 Model;
            public float4 Color;
        };

        struct V2F
        {
            float4 Position : SV_Position;
            float3 WorldNormal : TEXCOORD0;
            float4 Color : COLOR0;
        };

        static const float3 CubePositions[36] =
        {
            float3( 0.5, -0.5, -0.5), float3( 0.5,  0.5, -0.5), float3( 0.5,  0.5,  0.5),
            float3( 0.5, -0.5, -0.5), float3( 0.5,  0.5,  0.5), float3( 0.5, -0.5,  0.5),
            float3(-0.5,  0.5, -0.5), float3(-0.5, -0.5, -0.5), float3(-0.5, -0.5,  0.5),
            float3(-0.5,  0.5, -0.5), float3(-0.5, -0.5,  0.5), float3(-0.5,  0.5,  0.5),
            float3( 0.5,  0.5, -0.5), float3(-0.5,  0.5, -0.5), float3(-0.5,  0.5,  0.5),
            float3( 0.5,  0.5, -0.5), float3(-0.5,  0.5,  0.5), float3( 0.5,  0.5,  0.5),
            float3(-0.5, -0.5, -0.5), float3( 0.5, -0.5, -0.5), float3( 0.5, -0.5,  0.5),
            float3(-0.5, -0.5, -0.5), float3( 0.5, -0.5,  0.5), float3(-0.5, -0.5,  0.5),
            float3(-0.5, -0.5,  0.5), float3( 0.5, -0.5,  0.5), float3( 0.5,  0.5,  0.5),
            float3(-0.5, -0.5,  0.5), float3( 0.5,  0.5,  0.5), float3(-0.5,  0.5,  0.5),
            float3(-0.5,  0.5, -0.5), float3( 0.5,  0.5, -0.5), float3( 0.5, -0.5, -0.5),
            float3(-0.5,  0.5, -0.5), float3( 0.5, -0.5, -0.5), float3(-0.5, -0.5, -0.5),
        };

        static const float3 CubeNormals[6] =
        {
            float3( 1,  0,  0),
            float3(-1,  0,  0),
            float3( 0,  1,  0),
            float3( 0, -1,  0),
            float3( 0,  0,  1),
            float3( 0,  0, -1),
        };

        [shader("vertex")]
        V2F MainVS(uint vertexId : SV_VertexID)
        {
            CubeRoot root = gpu_load_root<CubeRoot>();
            float3 localPos = CubePositions[vertexId];
            float3 localNormal = CubeNormals[vertexId / 6u];
            float4 worldPos = mul(float4(localPos, 1.0f), root.Model);

            V2F output;
            output.Position = mul(worldPos, root.ViewProjection);
            output.WorldNormal = mul(float4(localNormal, 0.0f), root.Model).xyz;
            output.Color = root.Color;
            return output;
        }

        [shader("pixel")]
        float4 MainPS(V2F input) : SV_Target0
        {
            float3 lightDir = normalize(float3(-0.6f, -0.4f, 0.7f));
            float shade = 0.35f + 0.65f * max(dot(normalize(input.WorldNormal), lightDir), 0.0f);
            return float4(input.Color.rgb * shade, input.Color.a);
        }
        """;

    private readonly LLMSystem _llmSystem;
    private LLMAgent? _llmAgent;
    private LLMSession? _llmSession;
    private readonly SandboxPreference _preference;

    private string _modelId = "gpt-4o";
    private string _apiKey = "";
    private string _orgId = "";
    private string _customUri = "";

    private string _chatInput = "";
    private readonly List<(string Role, string Content)> _chatHistory = new();
    private readonly Dictionary<string, int> _toolMessageIndexByCallId = new();
    private bool _isWaitingForResponse = false;

    // Rendering fields
    private readonly CameraPerspective _camera;
    private readonly RenderGraph _renderGraph;
    private readonly RenderContext _renderContext;
    private readonly Material _cubeMaterial;
    private readonly Dictionary<string, Cube> _entities = new();

    /// <summary>Initializes the LLM sandbox and its rendering resources.</summary>
    /// <param name="setting">Engine settings for the game instance.</param>
    public Game(GameEngineSetting setting) : base(setting)
    {
        AddSystem(new ImGUISystem(this));

        // LLMSystem is a plain agent factory now (no engine system); it needs no ticking.
        _llmSystem = new LLMSystem(this);
        _preference = LoadPreference<SandboxPreference>("11-LLM", "config");

        if (AssetSystem.TryLoadRaw(BuiltInAssetsPath.Font_Default, out SafeMemoryHandle data))
        {
            var span = data.AsSpan();
            ImGUIRenderer.Instance!.AddFontForLanguage(span, FontLanguage.Basic);
            ImGUIRenderer.Instance!.AddFontForLanguage(span, FontLanguage.Chinese);
            ImGUIRenderer.Instance!.AddFontForLanguage(span, FontLanguage.Japanese);
            ImGUIRenderer.Instance!.AddFontForLanguage(span, FontLanguage.Korean);
            ImGUIRenderer.Instance!.AddFontForLanguage(span, FontLanguage.Cyrillic);
        }

        // Initialize rendering components
        _camera = new CameraPerspective
        {
            FieldOfView = 1.03f,
            AspectRatio = 16f / 9f,
            Near = 0.1f,
            Far = 1000f,
            ReverseInfiniteDepth = false,
        };
        _camera.Transform.Position = new Vector3(-10f, 0f, 0f);

        Shader cubeShader = RenderingSystem.Shaders.GetShaderFromSource(
            "LlmSandboxCube", "LlmSandboxCube.slang", CubeShaderSource, ShaderKind.Graphics);
        _cubeMaterial = cubeShader.CreateMaterial("llm_cube");
        _cubeMaterial.Rasterization = RasterizationState.CullNone;
        _cubeMaterial.Blend = BlendState.Opaque;

        _renderGraph = new RenderGraph(RenderingSystem, new Extent2D(MainView.Size.X, MainView.Size.Y), "LLMSandbox");
        _renderGraph.Use(new CubeSceneNode(this));
        _renderContext = new RenderContext(RenderingSystem, frameDataByteCount: 256 * 1024);

        // Add initial cube
        var initialCube = new Cube(ColorFloat.White);
        initialCube.Transform.Position = new Vector3(2, 0, 0);
        initialCube.Transform.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 8);
        _entities.Add("cube 1", initialCube);
    }

    protected override void OnStart()
    {
        _modelId = _preference.ModelId;
        _apiKey = _preference.ApiKey;
        _orgId = _preference.OrgId;
        _customUri = _preference.CustomUri;
    }

    protected override void OnStop()
    {
        _preference.ModelId = _modelId;
        _preference.ApiKey = _apiKey;
        _preference.OrgId = _orgId;
        _preference.CustomUri = _customUri;
        SavePreference("11-LLM", "config", _preference);
    }

    /// <inheritdoc />
    protected override void OnUpdate(float delta)
    {
        if (Input.IsKeyDown(KeyCode.Escape))
        {
            Stop();
        }

        RenderGraphTarget output = MainPresenter.CurrentRenderGraphTarget;
        if (output.IsValid)
        {
            if (output.Extent.Y > 0)
            {
                _camera.AspectRatio = (float)output.Extent.X / output.Extent.Y;
            }
            _renderGraph.Resize(output.Extent);

            bool begun = false;
            try
            {
                _renderContext.BeginFrame();
                begun = true;
                _renderGraph.Execute(_renderContext, output, delta, outputFinalUsage: RGUsage.ColorAttachment);
                MainPresenter.EnqueueFrameContext(_renderContext);
            }
            catch
            {
                if (begun)
                {
                    _renderContext.DiscardFrame();
                }
                throw;
            }
        }

        RenderConfigWindow();
        RenderChatWindow();
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        GraphicsDevice.WaitIdle();
        _renderGraph.Dispose();
        _renderContext.Dispose();
        base.Dispose();
    }

    private sealed class CubeSceneNode(Game game) : RenderGraphNode("CubeScene")
    {
        private RGTexture _colorTarget;
        private RGTexture _depthTarget;

        protected override void SetupPass(RenderGraphBuilder builder, RenderGraphPassBuilder pass)
        {
            _colorTarget = builder.Output;
            _depthTarget = builder.CreateTexture(new RGTextureDesc
            {
                Name = "SceneDepth",
                Format = Format.D32Float,
                Usage = TextureUsage.DepthStencilAttachment,
            });
            pass.Write(_colorTarget, RGUsage.ColorAttachmentWrite);
            pass.Write(_depthTarget, RGUsage.DepthStencil);
            pass.ProducesOutput();
        }

        protected override void ExecutePass(in RenderGraphContext context)
        {
            RenderContext rc = context.RenderContext;
            Extent2D vp = context.Viewport;

            ColorAttachment colorAttachment = new()
            {
                Target = context.GetRenderTarget(_colorTarget),
                Load = LoadOp.Clear,
                Store = StoreOp.Store,
                Clear = new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
            };
            DepthAttachment depthAttachment = new()
            {
                Target = context.GetRenderTarget(_depthTarget),
                Load = LoadOp.Clear,
                Store = StoreOp.Store,
                Clear = 1.0f,
            };
            RenderingDesc passDesc = new()
            {
                Colors = MemoryMarshal.CreateReadOnlySpan(ref colorAttachment, 1),
                Depth = depthAttachment,
            };

            using RenderContext.RenderScope render = rc.BeginRenderPass(passDesc);
            render.SetViewport(new Viewport { Width = vp.X, Height = vp.Y });
            render.SetScissor(new Scissor { Width = vp.X, Height = vp.Y });

            Matrix4x4 viewProjection = game._camera.ViewProjectionMatrix;
            foreach (Cube cube in game._entities.Values)
            {
                cube.OnDraw(in render, game._cubeMaterial, in viewProjection);
            }
        }
    }

    private void RenderConfigWindow()
    {
        ImGui.Begin("LLM System Configuration");

        ImGui.InputText("Model ID", ref _modelId, 128);
        ImGui.InputText("API Key", ref _apiKey, 128, ImGuiInputTextFlags.Password);
        ImGui.InputText("Org ID (Optional)", ref _orgId, 128);
        ImGui.InputText("Custom URI (Optional)", ref _customUri, 256);

        ImGui.Separator();

        if (_llmAgent != null)
        {
            ImGui.TextColored(new Vector4(0, 1, 0, 1), "Status: Connected");
            if (ImGui.Button("Disconnect"))
            {
                _llmAgent = null;
                _llmSession = null;
                _chatHistory.Clear();
            }
        }
        else
        {
            ImGui.TextColored(new Vector4(1, 0, 0, 1), "Status: Disconnected");
            if (ImGui.Button("Connect"))
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(_customUri) && Uri.TryCreate(_customUri, UriKind.Absolute, out var uri))
                    {
                         _llmAgent = _llmSystem.CreateAgent(new LLMAgentOptions
                         {
                             Endpoint = uri,
                             ApiKey = _apiKey,
                             ModelId = _modelId,
                             ToolInstances = new[] { this },
                         });
                    }
                    else
                    {
                        // Fallback to OpenAI default URI if no custom URI is provided
                        if (string.IsNullOrWhiteSpace(_apiKey))
                        {
                            throw new Exception("API Key is required");
                        }
                        _llmAgent = _llmSystem.CreateAgent(new LLMAgentOptions
                        {
                            Endpoint = new Uri("https://api.openai.com/v1"),
                            ApiKey = _apiKey,
                            ModelId = _modelId,
                            ToolInstances = new[] { this },
                        });
                    }
                    _llmSession = _llmAgent.CreateSession();
                }
                catch (Exception ex)
                {
                    _chatHistory.Add(("System", $"Connection Failed: {ex.Message}"));
                }
            }
        }

        ImGui.End();
    }

    private void RenderChatWindow()
    {
        if (_llmAgent == null)
        {
            return;
        }

        ImGui.Begin("LLM Chat");

        // Chat History
        float footerHeightToReserve = ImGui.GetStyle().ItemSpacing.Y + ImGui.GetFrameHeightWithSpacing();
        ImGui.BeginChild("ScrollingRegion", new Vector2(0, -footerHeightToReserve), ImGuiChildFlags.None, ImGuiWindowFlags.None);

        foreach (var (role, content) in _chatHistory)
        {
            switch (role)
            {
                case "User":
                    ImGui.TextColored(new Vector4(0.6f, 0.8f, 1.0f, 1.0f), "[User]:");
                    break;
                case "Tool":
                    ImGui.TextColored(new Vector4(1.0f, 0.85f, 0.45f, 1.0f), "[Tool]:");
                    break;
                case "System":
                    ImGui.TextColored(new Vector4(1.0f, 0.55f, 0.55f, 1.0f), "[System]:");
                    break;
                default:
                    ImGui.TextColored(new Vector4(0.6f, 1.0f, 0.6f, 1.0f), "[LLM]:");
                    break;
            }

            ImGui.TextWrapped(content);
            ImGui.Spacing();
        }

        if (_isWaitingForResponse)
        {
            ImGui.TextDisabled("LLM is generating...");
        }

        if (ImGui.GetScrollY() >= ImGui.GetScrollMaxY())
        {
            ImGui.SetScrollHereY(1.0f);
        }

        ImGui.EndChild();

        ImGui.Separator();

        // Chat Input
        bool reclaimFocus = false;
        ImGuiInputTextFlags inputFlags = ImGuiInputTextFlags.EnterReturnsTrue;
        if (_isWaitingForResponse) inputFlags |= ImGuiInputTextFlags.ReadOnly;

        if (ImGui.InputText("##Input", ref _chatInput, 1024, inputFlags))
        {
            SendMessage();
            reclaimFocus = true;
        }

        // Auto-focus on window apparition
        ImGui.SetItemDefaultFocus();
        if (reclaimFocus)
        {
            ImGui.SetKeyboardFocusHere(-1); // Auto focus previous widget
        }

        ImGui.SameLine();
        if (ImGui.Button("Send") && !_isWaitingForResponse)
        {
            SendMessage();
        }

        ImGui.End();
    }

    private async void SendMessage()
    {
        if (string.IsNullOrWhiteSpace(_chatInput) || _isWaitingForResponse)
        {
            return;
        }

        string userMessage = _chatInput;
        _chatInput = "";
        _chatHistory.Add(("User", userMessage));
        _toolMessageIndexByCallId.Clear();
        _isWaitingForResponse = true;

        try
        {
            int? llmMessageIndex = null;
            await foreach (var sessionEvent in _llmSession!.ChatEventsAsync(userMessage))
            {
                switch (sessionEvent)
                {
                    case TextDeltaEvent textDelta:
                        AppendAssistantText(ref llmMessageIndex, textDelta.Text);
                        break;
                    case ToolCallStartedEvent toolStarted:
                        AddToolStarted(toolStarted);
                        llmMessageIndex = null;
                        break;
                    case ToolCallCompletedEvent toolCompleted:
                        CompleteTool(toolCompleted);
                        llmMessageIndex = null;
                        break;
                    case ToolCallFailedEvent toolFailed:
                        FailTool(toolFailed);
                        llmMessageIndex = null;
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            _chatHistory.Add(("System", $"Error: {ex.Message}"));
        }
        finally
        {
            _isWaitingForResponse = false;
        }
    }

    private void AppendAssistantText(ref int? llmMessageIndex, string text)
    {
        if (llmMessageIndex == null)
        {
            llmMessageIndex = _chatHistory.Count;
            _chatHistory.Add(("LLM", ""));
        }

        var currentContent = _chatHistory[llmMessageIndex.Value].Content + text;
        _chatHistory[llmMessageIndex.Value] = ("LLM", currentContent);
    }

    private void AddToolStarted(ToolCallStartedEvent toolStarted)
    {
        var content = $"Tool: {toolStarted.ToolName}\nArgs: {FormatDisplayValue(toolStarted.Arguments)}";
        int index = _chatHistory.Count;
        _chatHistory.Add(("Tool", content));

        if (!string.IsNullOrEmpty(toolStarted.CallId))
        {
            _toolMessageIndexByCallId[toolStarted.CallId] = index;
        }
    }

    private void CompleteTool(ToolCallCompletedEvent toolCompleted)
    {
        string status = $"Status: completed in {toolCompleted.Duration.TotalMilliseconds:F0}ms\nResult: {FormatDisplayValue(toolCompleted.Result)}";
        UpdateToolLine(toolCompleted.CallId, toolCompleted.ToolName, status);
    }

    private void FailTool(ToolCallFailedEvent toolFailed)
    {
        string status = $"Status: failed in {toolFailed.Duration.TotalMilliseconds:F0}ms\nError: {toolFailed.ErrorType}: {toolFailed.Error}";
        UpdateToolLine(toolFailed.CallId, toolFailed.ToolName, status);
    }

    private void UpdateToolLine(string callId, string toolName, string status)
    {
        if (!string.IsNullOrEmpty(callId)
            && _toolMessageIndexByCallId.TryGetValue(callId, out int index)
            && index >= 0
            && index < _chatHistory.Count)
        {
            var current = _chatHistory[index];
            _chatHistory[index] = ("Tool", $"{current.Content}\n{status}");
            _toolMessageIndexByCallId.Remove(callId);
            return;
        }

        _chatHistory.Add(("Tool", $"Tool: {toolName}\n{status}"));
    }

    private static string FormatDisplayValue(object? value)
    {
        if (value == null)
        {
            return "null";
        }

        if (value is string text)
        {
            return text;
        }

        try
        {
            return JsonSerializer.Serialize(value);
        }
        catch
        {
            return value.ToString() ?? string.Empty;
        }
    }

    [AgentFunction]
    [Description("Get the list of cubes")]
    /// <summary>Lists the names of all cubes in the scene.</summary>
    /// <returns>Comma-separated cube names.</returns>
    public string ListCube()
    {
        return string.Join(", ", _entities.Keys);
    }

    [AgentFunction]
    [Description("Set the color of a cube")]
    /// <summary>Sets the color of a named cube.</summary>
    /// <param name="cubeName">Name of the cube to recolor.</param>
    /// <param name="color">Target color in <c>#RRGGBBAA</c> format.</param>
    /// <returns>A status message describing the result.</returns>
    public string SetCubeColor(
        [Description("The name of the cube to set the color of")] string cubeName,
        [Description("The color to set the cube to, the format should be like #RRGGBBAA")] string color
        )
    {
        if (!_entities.TryGetValue(cubeName, out var cube))
        {
            return $"Cube {cubeName} not found";
        }
        if (!ColorFloat.TryParse(color, out var colorFloat))
        {
            return $"Invalid color: {color}";
        }
        cube.Color = colorFloat;
        return $"Cube {cubeName} color set to {color}";
    }

    [AgentFunction(IsOnAgentThread = true)]
    [Description("Hello form")]
    /// <summary>Returns a greeting for the given name, used to demonstrate agent-thread functions.</summary>
    /// <param name="name">Name of the person to greet.</param>
    /// <returns>A greeting message.</returns>
    public string HelloForm([Description("The name of the person")] string name)
    {
        Thread.Sleep(500);
        return $"Hello {name} from Form";
    }
}

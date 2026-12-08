using System.Numerics;
using System.Threading.Tasks;
using Alco.Engine;
using Alco;
using Alco.Graphics;
using Alco.ImGUI;

/// <summary>Sandbox demonstrating the native file picker and its status reporting.</summary>
public class Game : GameEngine
{
    private readonly RenderContext _renderContext;

    private bool showWindow = true;
    private bool isPicking;
    private string lastPickStatus = "";

    /// <summary>Initializes the ImGui system and render context.</summary>
    /// <param name="setting">Engine settings for the game instance.</param>
    public Game(GameEngineSetting setting) : base(setting)
    {
        AddSystem(new ImGUISystem(this));
        _renderContext = new RenderContext(RenderingSystem);
    }

    /// <inheritdoc />
    protected override void OnUpdate(float delta)
    {
        if (Input.IsKeyDown(KeyCode.Escape))
        {
            Stop();
        }

        if (MainPresenter.HasValidFrame)
        {
            bool begun = false;
            try
            {
                _renderContext.BeginFrame();
                begun = true;

                ColorAttachment colorAttachment = new()
                {
                    Target = MainPresenter.CurrentRenderTarget,
                    Load = LoadOp.Clear,
                    Store = StoreOp.Store,
                    Clear = new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
                };
                RenderingDesc pass = new() { Colors = [colorAttachment] };
                using (_renderContext.BeginRenderPass(pass, [MainPresenter.SurfaceFormat]))
                {
                }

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

        RenderImGUIContent();
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        GraphicsDevice.WaitIdle();
        _renderContext.Dispose();
        base.Dispose();
    }

    private void RenderImGUIContent()
    {
        if (!showWindow)
        {
            return;
        }

        ImGui.Begin("File Picker Sandbox", ref showWindow);

        if (ImGui.Button(isPicking ? "Picking..." : "Open File Picker"))
        {
            if (!isPicking)
            {
                StartPickAsync();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button(isPicking ? "Picking..." : "Open Folder Picker"))
        {
            if (!isPicking)
            {
                StartPickFolderAsync();
            }
        }

        ImGui.SameLine();
        if (ImGui.Button(isPicking ? "Picking..." : "Open Save Dialog"))
        {
            if (!isPicking)
            {
                StartSaveAsync();
            }
        }

        if (!string.IsNullOrEmpty(lastPickStatus))
        {
            ImGui.Separator();
            ImGui.TextWrapped(lastPickStatus);
        }

        ImGui.End();
    }

    private async void StartPickAsync()
    {
        isPicking = true;
        lastPickStatus = "";
        try
        {
            string defaultPath = AppContext.BaseDirectory;

            DialogFileFilter[] filters =
            {
                new DialogFileFilter("Images", "png;jpg;jpeg;bmp;tga"),
                new DialogFileFilter("All", "*")
            };

            string[] files = await ((Sdl3Window)MainView).OpenFilePickerAsync(defaultPath, true, filters);
            lastPickStatus = files.Length == 0 ? "Canceled" : string.Join("\n", files);
        }
        catch (System.Exception ex)
        {
            lastPickStatus = ex.Message;
        }
        finally
        {
            isPicking = false;
        }
    }

    private async void StartPickFolderAsync()
    {
        isPicking = true;
        lastPickStatus = "";
        try
        {
            string defaultPath = AppContext.BaseDirectory;
            string[] folders = await ((Sdl3Window)MainView).OpenFolderPickerAsync(defaultPath, true);
            lastPickStatus = folders.Length == 0 ? "Canceled" : string.Join("\n", folders);
        }
        catch (System.Exception ex)
        {
            lastPickStatus = ex.Message;
        }
        finally
        {
            isPicking = false;
        }
    }

    private async void StartSaveAsync()
    {
        isPicking = true;
        lastPickStatus = "";
        try
        {
            string defaultPath = System.IO.Path.Combine(AppContext.BaseDirectory, "untitled.txt");

            DialogFileFilter[] filters =
            {
                new DialogFileFilter("Text", "txt;log"),
                new DialogFileFilter("All", "*")
            };

            string[] result = await ((Sdl3Window)MainView).OpenSaveFilePickerAsync(defaultPath, filters);
            lastPickStatus = result.Length == 0 ? "Canceled" : string.Join("\n", result);
        }
        catch (System.Exception ex)
        {
            lastPickStatus = ex.Message;
        }
        finally
        {
            isPicking = false;
        }
    }
}



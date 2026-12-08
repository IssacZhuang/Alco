using System.Numerics;
using Alco.Audio;
using Alco.Engine;
using Alco.Graphics;
using Alco.ImGUI;


/// <summary>Sandbox demonstrating audio source and streaming playback with adjustable gain and pitch.</summary>
public class Game : GameEngine
{
    private readonly RenderContext _renderContext;
    private readonly AudioSource _source;

    private float _gain = 1f;
    private float _pitch = 1f;

    private AudioStream? _stream;
    private float _streamGain = 1f;
    private float _streamPitch = 1f;

    /// <summary>Initializes the audio sample, stream, and render pipeline.</summary>
    /// <param name="setting">Engine settings for the game instance.</param>
    public Game(GameEngineSetting setting) : base(setting)
    {
        _renderContext = new RenderContext(RenderingSystem);
        AddSystem(new ImGUISystem(this));

        _source = AudioDevice.CreateAudioSource();
        _source.Gain = 1.5f;
    }

    /// <inheritdoc />
    protected override void OnUpdate(float delta)
    {
        ImGui.Begin("Audio Controls");

        if (ImGui.SliderFloat("Gain", ref _gain, -5, 5))
        {
            _source.Gain = _gain;
        }

        if (ImGui.SliderFloat("Pitch", ref _pitch, 0, 2))
        {
            _source.Pitch = _pitch;
        }

        if (ImGui.Button("play Shot.ogg"))
        {
            LoadAudioClipAsync("Shot.ogg");
        }

        if (ImGui.Button("play Song.ogg"))
        {
            LoadAudioClipAsync("Song.ogg");
        }

        if (ImGui.Button("play ShotPcm16.wav"))
        {
            LoadAudioClipAsync("ShotPcm16.wav");
        }

        if (ImGui.Button("play ShotPcm24.wav"))
        {
            LoadAudioClipAsync("ShotPcm24.wav");
        }

        if (ImGui.Button("play ShotPcm32.wav"))
        {
            LoadAudioClipAsync("ShotPcm32.wav");
        }

        if (ImGui.Button("play Song.wav"))
        {
            LoadAudioClipAsync("Song.wav");
        }

        if (ImGui.Button("play Song.flac"))
        {
            LoadAudioClipAsync("Song.flac");
        }

        bool isLooping = _source.IsLooping;
        if (ImGui.Checkbox("Is Looping", ref isLooping))
        {
            _source.IsLooping = isLooping;
        }

        bool isSpatial = _source.IsSpatial;
        if (ImGui.Checkbox("Is Spatial", ref isSpatial))
        {
            _source.IsSpatial = isSpatial;
        }

        float posX = _source.Position.X;
        if (ImGui.SliderFloat("Position X", ref posX, -100, 100))
        {
            _source.Position = new Vector3(posX, _source.Position.Y, _source.Position.Z);
        }

        float posY = _source.Position.Y;
        if (ImGui.SliderFloat("Position Y", ref posY, -100, 100))
        {
            _source.Position = new Vector3(_source.Position.X, posY, _source.Position.Z);
        }

        float posZ = _source.Position.Z;
        if (ImGui.SliderFloat("Position Z", ref posZ, -100, 100))
        {
            _source.Position = new Vector3(_source.Position.X, _source.Position.Y, posZ);
        }

        ImGui.Separator();
        ImGui.Text("Streaming BGM");

        if (ImGui.Button("stream Song.ogg"))
        {
            // Stream-based construction: the OGG is loaded on a background thread and decoded off the
            // main thread, so this click returns immediately and audio starts as soon as the load lands.
            Stream fileStream = new FileStream(Path.Combine("Assets", "Song.ogg"), FileMode.Open, FileAccess.Read, FileShare.Read);
            var provider = new VorbisStreamProvider(fileStream);
            _stream?.Dispose();
            _stream = AudioDevice.CreateAudioStream(provider);
            _stream.IsSpatial = false;
            _stream.IsLooping = true;
            _stream.Gain = _streamGain;
            _stream.Pitch = _streamPitch;
            _stream.Play();
        }

        if (ImGui.Button("stream Play"))
        {
            _stream?.Play();
        }

        if (ImGui.Button("stream Pause"))
        {
            _stream?.Pause();
        }

        if (ImGui.Button("stream Stop"))
        {
            _stream?.Stop();
        }

        if (ImGui.SliderFloat("stream Gain", ref _streamGain, 0, 2))
        {
            if (_stream != null) _stream.Gain = _streamGain;
        }

        if (ImGui.SliderFloat("stream Pitch", ref _streamPitch, 0, 2))
        {
            if (_stream != null) _stream.Pitch = _streamPitch;
        }

        bool streamLooping = _stream?.IsLooping ?? true;
        if (ImGui.Checkbox("stream Is Looping", ref streamLooping))
        {
            if (_stream != null) _stream.IsLooping = streamLooping;
        }

        bool streamSpatial = _stream?.IsSpatial ?? false;
        if (ImGui.Checkbox("stream Is Spatial", ref streamSpatial))
        {
            if (_stream != null) _stream.IsSpatial = streamSpatial;
        }

        ImGui.Text(_stream == null ? "stream: none" : $"stream: {_stream.State}");

        if (ImGui.Button("GC"))
        {
            GC.Collect(0);
            GC.Collect(1);
            GC.Collect(2);
            GC.WaitForPendingFinalizers();
        }

        ImGui.End();

        if (!MainPresenter.HasValidFrame)
        {
            return;
        }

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

    private async void LoadAudioClipAsync(string filename)
    {
        AudioClip audioClip = await AssetSystem.LoadAsync<AudioClip>(filename);
        _source.AudioClip = audioClip;
        _source.Play();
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
        _stream?.Dispose();
        _source.Dispose();
        base.Dispose();
    }
}
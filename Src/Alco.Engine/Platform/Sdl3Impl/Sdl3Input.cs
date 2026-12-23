using System.Collections.Frozen;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Alco;
using Alco.Rendering;
using SDL3;
using static SDL3.SDL3;

namespace Alco.Engine;

/// <summary>SDL3-backed implementation of the engine input system.</summary>
public unsafe class Sdl3Input : Input
{
    private const int MaxKeyCount = 512;
    private const int MaxMouseCount = 16;

    private struct State
    {
        public fixed bool iskeyDown[MaxKeyCount];
        public fixed bool iskeyUp[MaxKeyCount];
        public fixed bool iskeyPressing[MaxKeyCount];
        public fixed bool isMouseDown[MaxMouseCount];
        public fixed bool isMouseUp[MaxMouseCount];
        public fixed bool isMousePressing[MaxMouseCount];
    }
    private static readonly FrozenDictionary<SDL_Keycode, int> SdlKeyMap = BuildSdlKepMap();


    private State _state;
    private Vector2 _lastMousePosition;
    private Vector2 _mousePosition;
    private Vector2 _mouseDelta;
    private NativeCursor? _activeCursor;
    private Vector2 _mouseWheelDelta;
    private Vector2 _warpDelta;
    private Sdl3Window? _relativeMouseWindow;
    private bool _isRelativeMode;
    private bool _relativeTogglePending;
    private Vector2 _preRelativeMousePosition;

    private List<Sdl3Gamepad> _gamepadsRead = new();
    private List<Sdl3Gamepad> _gamepadsWrite = new();
    private readonly Dictionary<SDL_JoystickID, Sdl3Gamepad> _gamepadMap = new();
    private readonly List<SDL_JoystickID> _toRemove = new();
    private bool _isGamepadInputting;

    private sealed class SdlNativeCursor : NativeCursor
    {
        private SDL_Cursor _cursor;

        public SdlNativeCursor(SDL_Cursor cursor)
        {
            _cursor = cursor;
        }

        public SDL_Cursor Handle => _cursor;

        public override void Dispose()
        {
            if (_cursor.IsNull)
            {
                return;
            }
            SDL_DestroyCursor(_cursor);
            _cursor = SDL_Cursor.Null;
        }
    }


    /// <summary>
    /// Optional callback invoked when input code warps or resyncs the global mouse position.
    /// </summary>
    public Action<Vector2>? OnGlobalMousePositionChanged { get; set; }

    public override Vector2 MousePosition
    {
        get
        {
            return _mousePosition;
        }
        set
        {
            _ = SDL_WarpMouseGlobal((int)value.X, (int)value.Y);
            _mousePosition = value;
            OnGlobalMousePositionChanged?.Invoke(value);
        }
    }

    /// <inheritdoc />
    public override void WarpMousePreservingDelta(Vector2 globalPosition)
    {
        // SDL_WarpMouseGlobal truncates to integers, so we must track the
        // actual (truncated) position to keep MouseDelta accurate.
        // Otherwise sub-pixel warps create a feedback loop that cancels the displacement.
        Vector2 actual = new Vector2((int)globalPosition.X, (int)globalPosition.Y);
        // Read the CURRENT cursor position — _mousePosition may be stale because
        // Update() runs after the game logic that calls this method.
        // Using the stale value would absorb the user's mouse movement into _warpDelta.
        Vector2 currentPos = default;
        SDL_GetGlobalMouseState(&currentPos.X, &currentPos.Y);
        _warpDelta += actual - currentPos;
        _ = SDL_WarpMouseGlobal((int)globalPosition.X, (int)globalPosition.Y);
        _mousePosition = actual;
        OnGlobalMousePositionChanged?.Invoke(actual);
    }

    /// <inheritdoc />
    public override bool IsCursorVisible
    {
        get => SDL_CursorVisible();
        set
        {
            if (value)
            {
                SDL_ShowCursor();
            }
            else
            {
                SDL_HideCursor();
            }
        }
    }

    /// <inheritdoc />
    public override NativeCursor? CreateColorCursor(ReadOnlySpan<byte> encodedImage, int pixelWidth, int pixelHeight, Vector2 hotspot)
    {
        if (encodedImage.IsEmpty || pixelWidth <= 0 || pixelHeight <= 0)
        {
            return null;
        }

        byte* pixels = null;
        SDL_Surface* source = null;
        SDL_Surface* scaled = null;
        try
        {
            byte[] imageBytes = encodedImage.ToArray();
            pixels = ImageDecodeUtility.DecodeAuto(imageBytes, out int width, out int height);
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            source = SDL_CreateSurfaceFrom(width, height, SDL_PixelFormat.Rgba32, (nint)pixels, width * 4);
            if (source == null)
            {
                return null;
            }

            SDL_Surface* cursorSurface = source;
            if (width != pixelWidth || height != pixelHeight)
            {
                scaled = SDL_CreateSurface(pixelWidth, pixelHeight, SDL_PixelFormat.Rgba32);
                if (scaled == null || !SDL_BlitSurfaceScaled(source, null, scaled, null, SDL_ScaleMode.Linear))
                {
                    return null;
                }
                cursorSurface = scaled;
            }

            int hotX = Math.Clamp((int)MathF.Round(hotspot.X * pixelWidth), 0, pixelWidth - 1);
            int hotY = Math.Clamp((int)MathF.Round(hotspot.Y * pixelHeight), 0, pixelHeight - 1);

            SDL_Cursor cursor = SDL_CreateColorCursor(cursorSurface, hotX, hotY);
            if (cursor.IsNull)
            {
                Log.Warning($"Failed to create native cursor: {SDL_GetError()}");
                return null;
            }

            return new SdlNativeCursor(cursor);
        }
        catch (Exception exception)
        {
            Log.Warning($"Failed to create native cursor: {exception.Message}");
            return null;
        }
        finally
        {
            if (scaled != null)
            {
                SDL_DestroySurface(scaled);
            }
            if (source != null)
            {
                SDL_DestroySurface(source);
            }
            if (pixels != null)
            {
                NativeMemory.Free(pixels);
            }
        }
    }

    /// <inheritdoc />
    public override void SetCursor(NativeCursor? cursor)
    {
        if (ReferenceEquals(cursor, _activeCursor))
        {
            return;
        }

        _activeCursor = cursor;
        SDL_Cursor handle = cursor is SdlNativeCursor sdlCursor ? sdlCursor.Handle : SDL_GetDefaultCursor();
        if (!SDL_SetCursor(handle))
        {
            Log.Warning($"Failed to set native cursor: {SDL_GetError()}");
        }
    }

    /// <summary>
    /// The window relative mouse mode is applied to (the first created view).
    /// Set by the platform when the main window is created or closed.
    /// </summary>
    internal Sdl3Window? RelativeMouseWindow
    {
        get => _relativeMouseWindow;
        set => _relativeMouseWindow = value;
    }

    /// <inheritdoc />
    public override bool IsMouseRelativeMode
    {
        get => _isRelativeMode;
        set
        {
            if (_isRelativeMode == value)
            {
                return;
            }

            if (_relativeMouseWindow is null)
            {
                // No window has been created yet; nothing to lock the mouse to.
                _isRelativeMode = false;
                return;
            }

            if (value)
            {
                // Remember where the cursor is so it can be restored on exit.
                Vector2 global = default;
                SDL_GetGlobalMouseState(&global.X, &global.Y);
                _preRelativeMousePosition = global;
                _ = SDL_SetWindowRelativeMouseMode(_relativeMouseWindow.NativeWindow, true);
            }
            else
            {
                _ = SDL_SetWindowRelativeMouseMode(_relativeMouseWindow.NativeWindow, false);
                // Warp after disabling: while relative mode is active a warp may be
                // routed into the relative stream instead of moving the OS cursor.
                _ = SDL_WarpMouseGlobal(_preRelativeMousePosition.X, _preRelativeMousePosition.Y);
            }

            _isRelativeMode = value;
            _relativeTogglePending = true;

            // SDL flushes pending motion on mode switches; drain the relative
            // accumulator and resync the pixel-delta baseline so the frame after
            // the toggle reports exactly zero instead of a jump.
            Vector2 drained = default;
            _ = SDL_GetRelativeMouseState(&drained.X, &drained.Y);
            Vector2 resync = default;
            SDL_GetGlobalMouseState(&resync.X, &resync.Y);
            _mousePosition = resync;
            _lastMousePosition = resync;
            _warpDelta = Vector2.Zero;
            OnGlobalMousePositionChanged?.Invoke(resync);
        }
    }

    /// <summary>
    /// Detaches <paramref name="window"/> as the relative-mouse target if it currently
    /// holds that role, restoring the cursor first so it does not stay hidden.
    /// </summary>
    /// <param name="window">The window about to be closed.</param>
    internal void ReleaseRelativeMouseWindow(Sdl3Window window)
    {
        if (!ReferenceEquals(_relativeMouseWindow, window))
        {
            return;
        }

        IsMouseRelativeMode = false;
        _relativeMouseWindow = null;
    }

    public override Vector2 MouseDelta
    {
        get
        {
            return _mouseDelta;
        }
    }

    public override Vector2 MouseWheelDelta => _mouseWheelDelta;

    public override bool IsGamepadInputting => _isGamepadInputting;

    /// <summary>Creates an input system; call <see cref="Init"/> before use.</summary>
    public Sdl3Input()
    {

    }

    internal void Init()
    {
        Vector2 tmp = default;
        SDL_GetGlobalMouseState(&tmp.X, &tmp.Y);
        _mousePosition = tmp;
        _lastMousePosition = _mousePosition;
        _mouseDelta = new Vector2(0, 0);

        // Check if any gamepads are connected at startup
        // If so, default to gamepad mode so UI navigation works immediately
        if (SDL_HasGamepad())
        {
            _isGamepadInputting = true;
        }
    }


    internal void Update()
    {
        if (_relativeTogglePending)
        {
            // The mode switched since the last update: report a clean zero so the
            // transition never leaks a jump into MouseDelta.
            _relativeTogglePending = false;
            _mouseDelta = Vector2.Zero;
        }
        else if (_isRelativeMode)
        {
            // Relative mode: SDL reports accumulated raw device motion (mickeys),
            // unaffected by pointer acceleration, screen edges, or pixel rounding.
            Vector2 relative = default;
            _ = SDL_GetRelativeMouseState(&relative.X, &relative.Y);
            _mouseDelta = relative;

            // Keep the (hidden, confined) OS position fresh for GUI consumers.
            Vector2 global = default;
            _ = SDL_GetGlobalMouseState(&global.X, &global.Y);
            _mousePosition = global;
        }
        else
        {
            Vector2 tmp = default;
            SDL_GetGlobalMouseState(&tmp.X, &tmp.Y);
            _mousePosition = tmp;
            _mouseDelta = _mousePosition - _lastMousePosition - _warpDelta;
            _warpDelta = Vector2.Zero;
            _lastMousePosition = _mousePosition;
        }
        Reset();

        // reset per-frame gamepad transient states
        foreach (var gp in _gamepadMap.Values)
        {
            gp.ResetFrame();
            gp.UpdateTriggerButtons();
        }

        // Collect disconnected gamepads first to avoid modifying the dictionary during enumeration
        _toRemove.Clear();
        foreach (var g in _gamepadMap)
        {
            if (!g.Value.IsConnected)
            {
                _toRemove.Add(g.Key);
            }
        }

        for (int i = 0; i < _toRemove.Count; i++)
        {
            SDL_JoystickID id = _toRemove[i];
            if (_gamepadMap.TryGetValue(id, out var gp))
            {
                gp.CleanUp();
                _gamepadMap.Remove(id);
                DoGamepadDisconnected(gp);
            }
        }
        _toRemove.Clear();

        _gamepadsWrite.Clear();
        SDL_JoystickID* ids = SDL_GetGamepads(out int count);
        try
        {
            ReadOnlySpan<SDL_JoystickID> gamepads = ids == null ? default : new(ids, count);
            for (int i = 0; i < gamepads.Length; i++)
            {
                SDL_JoystickID id = gamepads[i];
                if (_gamepadMap.TryGetValue(id, out Sdl3Gamepad? g))
                {
                    _gamepadsWrite.Add(g);
                    continue;
                }

                SDL_Gamepad gamepad = SDL_OpenGamepad(id);
                g = new Sdl3Gamepad(gamepad);
                _gamepadMap[id] = g;
                _gamepadsWrite.Add(g);
                DoGamepadConnected(g);
            }
        }
        finally
        {
            SDL_free((nint)ids);
        }

        var oldRead = Interlocked.Exchange(ref _gamepadsRead, _gamepadsWrite);
        _gamepadsWrite = oldRead;
    }

    public override bool IsKeyDown(KeyCode key)
    {
        return _state.iskeyDown[(int)key];
    }

    public override bool IsKeyPressing(KeyCode key)
    {
        return _state.iskeyPressing[(int)key];
    }

    public override bool IsKeyUp(KeyCode key)
    {
        return _state.iskeyUp[(int)key];
    }

    public override bool IsMouseDown(Mouse button)
    {
        return _state.isMouseDown[(int)button];
    }

    public override bool IsMousePressing(Mouse button)
    {
        return _state.isMousePressing[(int)button];
    }

    public override bool IsMouseScrolling(out Vector2 delta)
    {
        delta = _mouseWheelDelta;
        return delta.X != 0 || delta.Y != 0;
    }

    public override bool IsMouseUp(Mouse button)
    {
        return _state.isMouseUp[(int)button];
    }


    internal void OnSdlKeyDown(SDL_Keycode key)
    {
        if(!SdlKeyMap.TryGetValue(key, out int k))
        {
            return;
        }
        if (!_state.iskeyPressing[k])
        {
            _state.iskeyDown[k] = true;
        }
        _state.iskeyPressing[k] = true;
        _isGamepadInputting = false;
        DoKeyDown((KeyCode)k);
    }

    internal void OnSdlKeyUp(SDL_Keycode key)
    {
        if(!SdlKeyMap.TryGetValue(key, out int k))
        {
            return;
        }
        _state.iskeyUp[k] = true;
        _state.iskeyPressing[k] = false;
        _isGamepadInputting = false;
        DoKeyUp((KeyCode)k);
    }

    internal void OnSdlMouseButtonDown(uint button)
    {
        Mouse b = ConvertMosueButton(button);
        _state.isMouseDown[(int)b] = true;
        _state.isMousePressing[(int)b] = true;
        _isGamepadInputting = false;
        DoMouseDown(b);
    }

    internal void OnSdlMouseButtonUp(uint button)
    {
        Mouse b = ConvertMosueButton(button);
        _state.isMouseUp[(int)b] = true;
        _state.isMousePressing[(int)b] = false;
        _isGamepadInputting = false;
        DoMouseUp(b);
    }

    internal void OnSdlMouseWheel(float x, float y)
    {
        _isGamepadInputting = false;
        _mouseWheelDelta = new Vector2(x, y);
    }

    internal void OnSdlGamepadButtonDown(SDL_JoystickID which, SDL_GamepadButton button)
    {
        _isGamepadInputting = true;
        if (_gamepadMap.TryGetValue(which, out var gp))
        {
            gp.RecordButtonDown(Sdl3Gamepad.ConvertButton(button));
        }
    }

    internal void OnSdlGamepadButtonUp(SDL_JoystickID which, SDL_GamepadButton button)
    {
        _isGamepadInputting = true;
        if (_gamepadMap.TryGetValue(which, out var gp))
        {
            gp.RecordButtonUp(Sdl3Gamepad.ConvertButton(button));
        }
    }

    internal void OnSdlGamepadAxisMotion(SDL_JoystickID which, SDL_GamepadAxis axis, short value)
    {
        _ = which;
        _ = axis;

        const short threshold = (short)(short.MaxValue * 0.1f);

        if (value > threshold || value < -threshold)
        {
            _isGamepadInputting = true;
        }
    }

    /// <summary>
    /// Marks a gamepad disconnected immediately when SDL reports device removal.
    /// </summary>
    /// <param name="which">The SDL joystick instance ID.</param>
    public void OnSdlGamepadRemoved(SDL_JoystickID which)
    {
        if (_gamepadMap.TryGetValue(which, out var gp))
        {
            gp.MarkDisconnected();
        }
    }

    private void Reset()
    {
        for (int i = 0; i < MaxKeyCount; i++)
        {
            _state.iskeyDown[i] = false;
            _state.iskeyUp[i] = false;
        }
        for (int i = 0; i < MaxMouseCount; i++)
        {
            _state.isMouseDown[i] = false;
            _state.isMouseUp[i] = false;
        }
        
        _mouseWheelDelta = Vector2.Zero;
    }

    private static Mouse ConvertMosueButton(uint button)
    {
        return button switch
        {
            SDL_BUTTON_LEFT => Mouse.Left,
            SDL_BUTTON_MIDDLE => Mouse.Middle,
            SDL_BUTTON_RIGHT => Mouse.Right,
            SDL_BUTTON_X1 => Mouse.Button4,
            SDL_BUTTON_X2 => Mouse.Button5,
            _ => Mouse.Unknown,
        };
    }


    private static FrozenDictionary<SDL_Keycode, int> BuildSdlKepMap()
    {
        Dictionary<SDL_Keycode, int> keyMap = new();
        keyMap[SDL_Keycode.Space] = (int)KeyCode.Space;
        keyMap[SDL_Keycode.Apostrophe] = (int)KeyCode.Apostrophe;
        keyMap[SDL_Keycode.Comma] = (int)KeyCode.Comma;
        keyMap[SDL_Keycode.Minus] = (int)KeyCode.Minus;
        keyMap[SDL_Keycode.Period] = (int)KeyCode.Period;
        keyMap[SDL_Keycode.Slash] = (int)KeyCode.Slash;
        keyMap[SDL_Keycode._0] = (int)KeyCode.Number0;
        keyMap[SDL_Keycode._1] = (int)KeyCode.Number1;
        keyMap[SDL_Keycode._2] = (int)KeyCode.Number2;
        keyMap[SDL_Keycode._3] = (int)KeyCode.Number3;
        keyMap[SDL_Keycode._4] = (int)KeyCode.Number4;
        keyMap[SDL_Keycode._5] = (int)KeyCode.Number5;
        keyMap[SDL_Keycode._6] = (int)KeyCode.Number6;
        keyMap[SDL_Keycode._7] = (int)KeyCode.Number7;
        keyMap[SDL_Keycode._8] = (int)KeyCode.Number8;
        keyMap[SDL_Keycode._9] = (int)KeyCode.Number9;
        keyMap[SDL_Keycode.Semicolon] = (int)KeyCode.Semicolon;
        keyMap[SDL_Keycode.Equals] = (int)KeyCode.Equal;
        keyMap[SDL_Keycode.A] = (int)KeyCode.A;
        keyMap[SDL_Keycode.B] = (int)KeyCode.B;
        keyMap[SDL_Keycode.C] = (int)KeyCode.C;
        keyMap[SDL_Keycode.D] = (int)KeyCode.D;
        keyMap[SDL_Keycode.E] = (int)KeyCode.E;
        keyMap[SDL_Keycode.F] = (int)KeyCode.F;
        keyMap[SDL_Keycode.G] = (int)KeyCode.G;
        keyMap[SDL_Keycode.H] = (int)KeyCode.H;
        keyMap[SDL_Keycode.I] = (int)KeyCode.I;
        keyMap[SDL_Keycode.J] = (int)KeyCode.J;
        keyMap[SDL_Keycode.K] = (int)KeyCode.K;
        keyMap[SDL_Keycode.L] = (int)KeyCode.L;
        keyMap[SDL_Keycode.M] = (int)KeyCode.M;
        keyMap[SDL_Keycode.N] = (int)KeyCode.N;
        keyMap[SDL_Keycode.O] = (int)KeyCode.O;
        keyMap[SDL_Keycode.P] = (int)KeyCode.P;
        keyMap[SDL_Keycode.Q] = (int)KeyCode.Q;
        keyMap[SDL_Keycode.R] = (int)KeyCode.R;
        keyMap[SDL_Keycode.S] = (int)KeyCode.S;
        keyMap[SDL_Keycode.T] = (int)KeyCode.T;
        keyMap[SDL_Keycode.U] = (int)KeyCode.U;
        keyMap[SDL_Keycode.V] = (int)KeyCode.V;
        keyMap[SDL_Keycode.W] = (int)KeyCode.W;
        keyMap[SDL_Keycode.X] = (int)KeyCode.X;
        keyMap[SDL_Keycode.Y] = (int)KeyCode.Y;
        keyMap[SDL_Keycode.Z] = (int)KeyCode.Z;
        keyMap[SDL_Keycode.LeftBracket] = (int)KeyCode.LeftBracket;
        keyMap[SDL_Keycode.Backslash] = (int)KeyCode.BackSlash;
        keyMap[SDL_Keycode.RightBracket] = (int)KeyCode.RightBracket;
        keyMap[SDL_Keycode.Grave] = (int)KeyCode.GraveAccent;
        //world 1,2 ??
        keyMap[SDL_Keycode.Escape] = (int)KeyCode.Escape;
        keyMap[SDL_Keycode.Return] = (int)KeyCode.Enter;
        keyMap[SDL_Keycode.Tab] = (int)KeyCode.Tab;
        keyMap[SDL_Keycode.Backspace] = (int)KeyCode.Backspace;
        keyMap[SDL_Keycode.Insert] = (int)KeyCode.Insert;
        keyMap[SDL_Keycode.Delete] = (int)KeyCode.Delete;
        keyMap[SDL_Keycode.Right] = (int)KeyCode.Right;
        keyMap[SDL_Keycode.Left] = (int)KeyCode.Left;
        keyMap[SDL_Keycode.Down] = (int)KeyCode.Down;
        keyMap[SDL_Keycode.Up] = (int)KeyCode.Up;
        keyMap[SDL_Keycode.PageUp] = (int)KeyCode.PageUp;
        keyMap[SDL_Keycode.PageDown] = (int)KeyCode.PageDown;
        keyMap[SDL_Keycode.Home] = (int)KeyCode.Home;
        keyMap[SDL_Keycode.End] = (int)KeyCode.End;
        keyMap[SDL_Keycode.Capslock] = (int)KeyCode.CapsLock;
        keyMap[SDL_Keycode.ScrollLock] = (int)KeyCode.ScrollLock;
        keyMap[SDL_Keycode.NumLockClear] = (int)KeyCode.NumLock;
        keyMap[SDL_Keycode.PrintScreen] = (int)KeyCode.PrintScreen;
        keyMap[SDL_Keycode.Pause] = (int)KeyCode.Pause;
        //f1-f24
        keyMap[SDL_Keycode.F1] = (int)KeyCode.F1;
        keyMap[SDL_Keycode.F2] = (int)KeyCode.F2;
        keyMap[SDL_Keycode.F3] = (int)KeyCode.F3;
        keyMap[SDL_Keycode.F4] = (int)KeyCode.F4;
        keyMap[SDL_Keycode.F5] = (int)KeyCode.F5;
        keyMap[SDL_Keycode.F6] = (int)KeyCode.F6;
        keyMap[SDL_Keycode.F7] = (int)KeyCode.F7;
        keyMap[SDL_Keycode.F8] = (int)KeyCode.F8;
        keyMap[SDL_Keycode.F9] = (int)KeyCode.F9;
        keyMap[SDL_Keycode.F10] = (int)KeyCode.F10;
        keyMap[SDL_Keycode.F11] = (int)KeyCode.F11;
        keyMap[SDL_Keycode.F12] = (int)KeyCode.F12;
        keyMap[SDL_Keycode.F13] = (int)KeyCode.F13;
        keyMap[SDL_Keycode.F14] = (int)KeyCode.F14;
        keyMap[SDL_Keycode.F15] = (int)KeyCode.F15;
        keyMap[SDL_Keycode.F16] = (int)KeyCode.F16;
        keyMap[SDL_Keycode.F17] = (int)KeyCode.F17;
        keyMap[SDL_Keycode.F18] = (int)KeyCode.F18;
        keyMap[SDL_Keycode.F19] = (int)KeyCode.F19;
        keyMap[SDL_Keycode.F20] = (int)KeyCode.F20;
        keyMap[SDL_Keycode.F21] = (int)KeyCode.F21;
        keyMap[SDL_Keycode.F22] = (int)KeyCode.F22;
        keyMap[SDL_Keycode.F23] = (int)KeyCode.F23;
        keyMap[SDL_Keycode.F24] = (int)KeyCode.F24;
        //keypad
        keyMap[SDL_Keycode.Kp0] = (int)KeyCode.Keypad0;
        keyMap[SDL_Keycode.Kp1] = (int)KeyCode.Keypad1;
        keyMap[SDL_Keycode.Kp2] = (int)KeyCode.Keypad2;
        keyMap[SDL_Keycode.Kp3] = (int)KeyCode.Keypad3;
        keyMap[SDL_Keycode.Kp4] = (int)KeyCode.Keypad4;
        keyMap[SDL_Keycode.Kp5] = (int)KeyCode.Keypad5;
        keyMap[SDL_Keycode.Kp6] = (int)KeyCode.Keypad6;
        keyMap[SDL_Keycode.Kp7] = (int)KeyCode.Keypad7;
        keyMap[SDL_Keycode.Kp8] = (int)KeyCode.Keypad8;
        keyMap[SDL_Keycode.Kp9] = (int)KeyCode.Keypad9;
        keyMap[SDL_Keycode.KpDecimal] = (int)KeyCode.KeypadDecimal;
        keyMap[SDL_Keycode.KpDivide] = (int)KeyCode.KeypadDivide;
        keyMap[SDL_Keycode.KpMultiply] = (int)KeyCode.KeypadMultiply;
        keyMap[SDL_Keycode.KpMinus] = (int)KeyCode.KeypadSubtract;
        keyMap[SDL_Keycode.KpPlus] = (int)KeyCode.KeypadAdd;
        keyMap[SDL_Keycode.KpEnter] = (int)KeyCode.KeypadEnter;
        keyMap[SDL_Keycode.KpEquals] = (int)KeyCode.KeypadEqual;
        //left right shift, control, alt, super
        keyMap[SDL_Keycode.LeftShift] = (int)KeyCode.ShiftLeft;
        keyMap[SDL_Keycode.LeftControl] = (int)KeyCode.ControlLeft;
        keyMap[SDL_Keycode.LeftAlt] = (int)KeyCode.AltLeft;
        keyMap[SDL_Keycode.LeftGui] = (int)KeyCode.SuperLeft;//windows key/ mac command key
        keyMap[SDL_Keycode.RightShift] = (int)KeyCode.ShiftRight;
        keyMap[SDL_Keycode.RightControl] = (int)KeyCode.ControlRight;
        keyMap[SDL_Keycode.RightAlt] = (int)KeyCode.AltRight;
        keyMap[SDL_Keycode.RightGui] = (int)KeyCode.SuperRight;//windows key/ mac command key
        //menu
        keyMap[SDL_Keycode.Menu] = (int)KeyCode.Menu;

        return keyMap.ToFrozenDictionary();
    }

    public override void CopyToClipboard(ReadOnlySpan<char> text)
    {
        SDL_SetClipboardText(text);
    }

    public override ReadOnlySpan<char> GetClipboardText()
    {
        return SDL_GetClipboardText();
    }

    public override IReadOnlyList<Gamepad> GetGamepads()
    {
        return _gamepadsRead;
    }
}

// public enum KeyCode
// {
//     Unknown,
//     Space,
//     Apostrophe,
//     Comma,
//     Minus,
//     Period,
//     Slash,
//     Number0,
//     D0,
//     Number1,
//     Number2,
//     Number3,
//     Number4,
//     Number5,
//     Number6,
//     Number7,
//     Number8,
//     Number9,
//     Semicolon,
//     Equal,
//     A,
//     B,
//     C,
//     D,
//     E,
//     F,
//     G,
//     H,
//     I,
//     J,
//     K,
//     L,
//     M,
//     N,
//     O,
//     P,
//     Q,
//     R,
//     S,
//     T,
//     U,
//     V,
//     W,
//     X,
//     Y,
//     Z,
//     LeftBracket,
//     BackSlash,
//     RightBracket,
//     GraveAccent,
//     World1,
//     World2,
//     Escape,
//     Enter,
//     Tab,
//     Backspace,
//     Insert,
//     Delete,
//     Right,
//     Left,
//     Down,
//     Up,
//     PageUp,
//     PageDown,
//     Home,
//     End,
//     CapsLock,
//     ScrollLock,
//     NumLock,
//     PrintScreen,
//     Pause,
//     F1,
//     F2,
//     F3,
//     F4,
//     F5,
//     F6,
//     F7,
//     F8,
//     F9,
//     F10,
//     F11,
//     F12,
//     F13,
//     F14,
//     F15,
//     F16,
//     F17,
//     F18,
//     F19,
//     F20,
//     F21,
//     F22,
//     F23,
//     F24,
//     F25,
//     Keypad0,
//     Keypad1,
//     Keypad2,
//     Keypad3,
//     Keypad4,
//     Keypad5,
//     Keypad6,
//     Keypad7,
//     Keypad8,
//     Keypad9,
//     KeypadDecimal,
//     KeypadDivide,
//     KeypadMultiply,
//     KeypadSubtract,
//     KeypadAdd,
//     KeypadEnter,
//     KeypadEqual,
//     ShiftLeft,
//     ControlLeft,
//     AltLeft,
//     SuperLeft,
//     ShiftRight,
//     ControlRight,
//     AltRight,
//     SuperRight,
//     Menu,
// }

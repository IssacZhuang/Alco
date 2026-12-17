using System.Drawing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SDL3;
using Alco.Graphics;
using Alco.Graphics.LowLevel;
using Alco.Engine.MacOS;

using static SDL3.SDL3;
using System.Text;

namespace Alco.Engine;

/// <summary>
/// Provides an SDL 3 window and its engine-owned rendering swapchain.
/// </summary>
/// <remarks>
/// Create and dispose windows on the SDL main thread, releasing GPU resources that retain the surface first.
/// </remarks>
public unsafe partial class Sdl3Window : View
{
    private static readonly byte* PropertyId_HWND = Utf8CustomMarshaller.ConvertToUnmanaged("SDL.window.win32.hwnd");
    private static readonly byte* PropertyId_NS_WINDOW = Utf8CustomMarshaller.ConvertToUnmanaged("SDL.window.cocoa.window");

    private static readonly byte* PropertyId_WAYLAND_DISPLAY = Utf8CustomMarshaller.ConvertToUnmanaged("SDL.window.wayland.display");
    private static readonly byte* PropertyId_WAYLAND_SURFACE = Utf8CustomMarshaller.ConvertToUnmanaged("SDL.window.wayland.surface");

    private static readonly byte* PropertyId_X11_DISPLAY = Utf8CustomMarshaller.ConvertToUnmanaged("SDL.window.x11.display");
    private static readonly byte* PropertyId_X11_WINDOW = Utf8CustomMarshaller.ConvertToUnmanaged("SDL.window.x11.window");


    private const uint DefaultSwapchainImageCount = 3;

    private readonly SDL_Window _window;
    private readonly SDL_WindowID _windowId;
    private readonly GPUSwapchain _swapchain;
    private readonly bool _isBorderless;
    private string _title;
    private uint2 _size;
    private int2 _position;
    private Vector2 _cachedGlobalMouse;
    private bool _useFrameCache;

    internal SDL_WindowID WindowId => _windowId;

    /// <summary>Gets the underlying SDL window handle.</summary>
    public SDL_Window NativeWindow => _window;

    public override WindowMode WindowMode
    {
        get
        {
            return ConvertWindowMode(SDL_GetWindowFlags(_window));
        }
        set
        {
            SDL_WindowFlags currentFlags = SDL_GetWindowFlags(_window);
            switch (value)
            {
                case WindowMode.Normal:
                    _ = SDL_SetWindowFullscreen(_window, false);
                    if (!_isBorderless && (currentFlags & SDL_WindowFlags.Borderless) != 0)
                    {
                        _ = SDL_SetWindowBordered(_window, true);
                    }
                    if ((currentFlags & SDL_WindowFlags.Fullscreen) == 0
                        && (currentFlags & (SDL_WindowFlags.Minimized | SDL_WindowFlags.Maximized)) != 0)
                    {
                        _ = SDL_RestoreWindow(_window);
                    }
                    break;
                case WindowMode.Minimized:
                    _ = SDL_MinimizeWindow(_window);
                    break;
                case WindowMode.Maximized:
                    if ((currentFlags & SDL_WindowFlags.Fullscreen) != 0)
                    {
                        _ = SDL_SetWindowFullscreen(_window, false);
                    }
                    _ = SDL_MaximizeWindow(_window);
                    break;
                case WindowMode.ExclusiveFullscreen:
                    ApplyExclusiveFullscreenMode();
                    _ = SDL_SetWindowFullscreen(_window, true);
                    break;
                case WindowMode.BorderlessFullscreen:
                    _ = SDL_SetWindowFullscreenMode(_window, null);
                    _ = SDL_SetWindowFullscreen(_window, true);
                    break;
            }
            RefreshWindowMetrics();
        }
    }

    public override int2 Position
    {
        get => _useFrameCache ? _position : QueryWindowPosition();
        set
        {
            _ = SDL_SetWindowPosition(_window, value.X, value.Y);
            RefreshWindowMetrics();
        }
    }

    public override bool IsFocused => (SDL_GetWindowFlags(_window) & SDL_WindowFlags.InputFocus) != 0;

    public override Vector2 MousePosition
    {
        get
        {
            if (_useFrameCache)
            {
                return _cachedGlobalMouse - new Vector2(_position.X, _position.Y);
            }

            Vector2 globalPosition = default;
            SDL_GetGlobalMouseState(&globalPosition.X, &globalPosition.Y);
            Vector2 windowPosition = QueryWindowPosition();
            return globalPosition - windowPosition;
        }
    }

    public override uint2 Size
    {
        get => _useFrameCache ? _size : QueryWindowSize();
        set
        {
            _ = SDL_SetWindowSize(_window, (int)value.X, (int)value.Y);
            RefreshWindowMetrics();
        }
    }
    public override string Title
    {
        get
        {
            return _title;
        }
        set
        {
            SDL_SetWindowTitle(_window, value);
            _title = value;
        }
    }

    public override GPUSwapchain? Swapchain
    {
        get => _swapchain;
    }

    /// <summary>Refreshes cached window position and size from SDL.</summary>
    public void RefreshWindowMetrics()
    {
        _position = QueryWindowPosition();
        _size = QueryWindowSize();
    }

    /// <summary>Updates the cached window size in pixels.</summary>
    /// <param name="size">The new window size.</param>
    public void UpdateCachedSize(uint2 size)
    {
        _size = size;
    }

    /// <summary>Updates the cached window position in screen coordinates.</summary>
    /// <param name="position">The new window position.</param>
    public void UpdateCachedPosition(int2 position)
    {
        _position = position;
    }

    /// <summary>Updates the cached global mouse coordinates for frame-scoped queries.</summary>
    /// <param name="globalMousePosition">The current global mouse position.</param>
    public void SyncFrameMousePosition(Vector2 globalMousePosition)
    {
        _cachedGlobalMouse = globalMousePosition;
        _useFrameCache = true;
    }

    private int2 QueryWindowPosition()
    {
        int2 result = default;
        SDL_GetWindowPosition(_window, out result.X, out result.Y);
        return result;
    }

    private uint2 QueryWindowSize()
    {
        SDL_GetWindowSize(_window, out int x, out int y);
        return new uint2(x, y);
    }

    /// <summary>
    /// Creates an SDL window and its swapchain on the SDL main thread.
    /// </summary>
    /// <param name="device">The device used to create and synchronously release the swapchain.</param>
    /// <param name="setting">The window and presentation settings.</param>
    public Sdl3Window(GPUDevice device, ViewSetting setting)
    {
        _title = setting.Title;
        _isBorderless = setting.IsBorderless;
        try
        {
            SDL_WindowFlags flags = ConvertToWindowFlags(setting.WindowMode);

            if (setting.IsBorderless)
            {
                flags |= SDL_WindowFlags.Borderless;
            }

            if (setting.IsTransparent)
            {
                flags |= SDL_WindowFlags.Transparent;
            }

            _window = SDL_CreateWindow(setting.Title, setting.Width, setting.Height, flags);
            if (_window.IsNull)
            {
                throw new Exception("Failed to create SDL window");
            }

            if (setting.WindowMode == WindowMode.ExclusiveFullscreen)
            {
                ApplyExclusiveFullscreenMode();
            }

            _windowId = SDL_GetWindowID(_window);
            RefreshWindowMetrics();

            SwapchainDesc descriptor = new()
            {
                Surface = GetSurfaceSource(_window, setting.LinuxUseWayland),
                Extent = new Extent2D(_size.X, _size.Y),
                Format = setting.SurfaceFormat ?? Format.Undefined,
                DesiredImageCount = DefaultSwapchainImageCount,
                VSync = setting.VSync,
            };

            _swapchain = device.CreateSwapchain(descriptor);
        }
        catch
        {
            GC.SuppressFinalize(this);
            if (!_window.IsNull)
            {
                SDL_DestroyWindow(_window);
            }
            throw;
        }
    }

    private Sdl3Window(GPUDevice device, SDL_Window window, Format surfaceFormat)
    {
        _window = window;
        _isBorderless = (SDL_GetWindowFlags(_window) & SDL_WindowFlags.Borderless) != 0;
        try
        {
            _windowId = SDL_GetWindowID(_window);
            RefreshWindowMetrics();
            _title = SDL_GetWindowTitle(window) ?? string.Empty;
            _swapchain = device.CreateSwapchain(new SwapchainDesc
            {
                Surface = GetSurfaceSource(_window, false),
                Extent = new Extent2D(_size.X, _size.Y),
                Format = surfaceFormat,
                DesiredImageCount = DefaultSwapchainImageCount,
            });
        }
        catch
        {
            GC.SuppressFinalize(this);
            SDL_DestroyWindow(_window);
            throw;
        }
    }

    public override void SetTextInputArea(int x, int y, int width, int height, int cursor)
    {
        Rectangle rectangle = new Rectangle(x, y, width, height);
        var _ = SDL_SetTextInputArea(_window, &rectangle, cursor);
    }

    protected override void StartTextInput()
    {
        _ = SDL_StartTextInput(_window);
    }

    protected override void EndTextInput()
    {
        _ = SDL_StopTextInput(_window);
    }

    public override void Close()
    {

    }

    /// <summary>
    /// Releases the engine-owned swapchain before destroying the SDL window.
    /// </summary>
    /// <param name="disposing">Whether disposal was explicitly requested on the SDL main thread.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // The native window and main thread must outlive the swapchain.
            _swapchain.Destroy();

            if (!_window.IsNull)
            {
                SDL_DestroyWindow(_window);
            }
        }
    }

    private void ApplyExclusiveFullscreenMode()
    {
        if (!TryGetExclusiveDisplayMode(out SDL_DisplayMode exclusiveMode))
        {
            return;
        }

        _ = SDL_SetWindowFullscreenMode(_window, &exclusiveMode);
    }

    private bool TryGetExclusiveDisplayMode(out SDL_DisplayMode mode)
    {
        mode = default;
        SDL_DisplayID display = SDL_GetDisplayForWindow(_window);
        if (display == 0)
        {
            return false;
        }

        SDL_DisplayMode* desktopMode = SDL_GetDesktopDisplayMode(display);
        if (desktopMode == null)
        {
            return false;
        }

        SDL_DisplayMode closest = default;
        bool includeHighDensity = desktopMode->pixel_density > 1.0f;
        if (SDL_GetClosestFullscreenDisplayMode(display, desktopMode->w, desktopMode->h, desktopMode->refresh_rate, includeHighDensity, &closest))
        {
            mode = closest;
            return true;
        }

        mode = *desktopMode;
        return true;
    }

    private static SDL_WindowFlags ConvertToWindowFlags(WindowMode mode)
    {
        return mode switch
        {
            WindowMode.Normal => SDL_WindowFlags.Resizable,
            WindowMode.Minimized => SDL_WindowFlags.Resizable | SDL_WindowFlags.Minimized,
            WindowMode.Maximized => SDL_WindowFlags.Resizable | SDL_WindowFlags.Maximized,
            WindowMode.ExclusiveFullscreen => SDL_WindowFlags.Fullscreen | SDL_WindowFlags.Resizable,
            WindowMode.BorderlessFullscreen => SDL_WindowFlags.Fullscreen | SDL_WindowFlags.Resizable,
            _ => SDL_WindowFlags.Resizable
        };
    }

    private WindowMode ConvertWindowMode(SDL_WindowFlags flags)
    {
        if ((flags & SDL_WindowFlags.Fullscreen) != 0)
        {
            return SDL_GetWindowFullscreenMode(_window) == null
                ? WindowMode.BorderlessFullscreen
                : WindowMode.ExclusiveFullscreen;
        }

        if ((flags & SDL_WindowFlags.Maximized) != 0)
        {
            return WindowMode.Maximized;
        }

        if ((flags & SDL_WindowFlags.Minimized) != 0)
        {
            return WindowMode.Minimized;
        }

        return WindowMode.Normal;
    }


    /// <summary>
    /// Get the surface source for the window
    /// </summary>
    /// <param name="window">The window to get the surface source for</param>
    /// <param name="useWayland">Whether to use Wayland. Only used on Linux</param>
    /// <returns>The surface source for the window</returns>
    public static SurfaceSource GetSurfaceSource(SDL_Window window, bool useWayland)
    {
        if (OperatingSystem.IsWindows())
        {

            IntPtr hwnd = SDL_GetPointerProperty(SDL_GetWindowProperties(window), PropertyId_HWND, IntPtr.Zero);
            IntPtr hinstance = GetModuleHandleW(null);
            return SurfaceSource.FromWin32(hwnd, hinstance);
        }
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst())
        {
            NSWindow nsWindow = new NSWindow(SDL_GetPointerProperty(SDL_GetWindowProperties(window), PropertyId_NS_WINDOW, IntPtr.Zero));
            NSView contentView = nsWindow.contentView;
            CAMetalLayer layer = CAMetalLayer.New();
            contentView.wantsLayer = true;
            contentView.layer = layer.Handle;
            ObjectiveCRuntime.objc_msgSend(layer.Handle, Selectors.release);

            return SurfaceSource.FromMetalLayer(layer.Handle);
        }
        else if (OperatingSystem.IsLinux())
        {
            if (useWayland)
            {
                IntPtr display = SDL_GetPointerProperty(SDL_GetWindowProperties(window), PropertyId_WAYLAND_DISPLAY, IntPtr.Zero);
                IntPtr surface = SDL_GetPointerProperty(SDL_GetWindowProperties(window), PropertyId_WAYLAND_SURFACE, IntPtr.Zero);
                return SurfaceSource.FromWayland(display, surface);
            }
            else
            {
                IntPtr display = SDL_GetPointerProperty(SDL_GetWindowProperties(window), PropertyId_X11_DISPLAY, IntPtr.Zero);
                ulong xWindow = (ulong)SDL_GetPointerProperty(SDL_GetWindowProperties(window), PropertyId_X11_WINDOW, IntPtr.Zero);
                return SurfaceSource.FromXlib(display, (nuint)xWindow);
            }
        }

        throw new PlatformNotSupportedException();
    }


    /// <summary>
    /// Creates an SDL window that wraps an already-existing native Win32 window instead of
    /// creating a new OS-level window; <paramref name="hwnd"/> is the window handle to adopt.
    /// </summary>
    public static Sdl3Window CreateFromHWND(GPUDevice device, IntPtr hwnd, ViewSetting setting)
    {
        SDL_PropertiesID props = 0;

        try
        {
            props = CreateProperties(setting);
            SDL_SetPointerProperty(props, SDL_PROP_WINDOW_CREATE_WIN32_HWND_POINTER, hwnd);
            SDL_Window window = SDL_CreateWindowWithProperties(props);
            if (window.IsNull)
            {
                throw new Exception($"Failed to create SDL window: {SDL_GetError()}");
            }

            return new Sdl3Window(device, window, setting.SurfaceFormat ?? Format.Undefined);
        }
        finally
        {
            SDL_DestroyProperties(props);
        }
    }

    /// <summary>Creates an SDL window that adopts an existing X11 window.</summary>
    /// <param name="device">The device used to create the swapchain.</param>
    /// <param name="xWindow">The X11 window identifier.</param>
    /// <param name="setting">The window and presentation settings.</param>
    /// <returns>The created window.</returns>
    public static Sdl3Window CreateFromXID(GPUDevice device, long xWindow, ViewSetting setting)
    {
        SDL_PropertiesID props = 0;

        try
        {
            props = CreateProperties(setting);
            SDL_SetNumberProperty(props, SDL_PROP_WINDOW_X11_WINDOW_NUMBER, xWindow);
            SDL_Window window = SDL_CreateWindowWithProperties(props);
            if (window.IsNull)
            {
                throw new Exception($"Failed to create SDL window: {SDL_GetError()}");
            }

            return new Sdl3Window(device, window, setting.SurfaceFormat ?? Format.Undefined);
        }
        finally
        {
            SDL_DestroyProperties(props);
        }
    }

    /// <summary>Creates an SDL window that adopts an existing Cocoa window and optional view.</summary>
    /// <param name="device">The device used to create the swapchain.</param>
    /// <param name="NSWindow">The Cocoa window handle.</param>
    /// <param name="NSView">The Cocoa view handle, or zero to use the window's view.</param>
    /// <param name="setting">The window and presentation settings.</param>
    /// <returns>The created window.</returns>
    public static Sdl3Window CreateFromNSWindow(GPUDevice device, IntPtr NSWindow, IntPtr NSView, ViewSetting setting)
    {
        SDL_PropertiesID props = 0;

        try
        {
            props = CreateProperties(setting);
            SDL_SetPointerProperty(props, SDL_PROP_WINDOW_CREATE_COCOA_WINDOW_POINTER, NSWindow);
            if (NSView != IntPtr.Zero)
            {
                SDL_SetPointerProperty(props, SDL_PROP_WINDOW_CREATE_COCOA_VIEW_POINTER, NSView);
            }
            SDL_Window window = SDL_CreateWindowWithProperties(props);
            if (window.IsNull)
            {
                throw new Exception($"Failed to create SDL window: {SDL_GetError()}");
            }

            return new Sdl3Window(device, window, setting.SurfaceFormat ?? Format.Undefined);
        }
        finally
        {
            SDL_DestroyProperties(props);
        }
    }

    /// <summary>Creates an SDL window that adopts an existing Wayland surface.</summary>
    /// <param name="device">The device used to create the swapchain.</param>
    /// <param name="surface">The Wayland surface handle.</param>
    /// <param name="setting">The window and presentation settings.</param>
    /// <returns>The created window.</returns>
    public static Sdl3Window CreateFromWaylandSurface(GPUDevice device, IntPtr surface, ViewSetting setting)
    {
        SDL_PropertiesID props = 0;

        try
        {
            props = CreateProperties(setting);
            SDL_SetPointerProperty(props, SDL_PROP_WINDOW_CREATE_WAYLAND_WL_SURFACE_POINTER, surface);
            SDL_Window window = SDL_CreateWindowWithProperties(props);
            if (window.IsNull)
            {
                throw new Exception($"Failed to create SDL window: {SDL_GetError()}");
            }

            return new Sdl3Window(device, window, setting.SurfaceFormat ?? Format.Undefined);
        }
        finally
        {
            SDL_DestroyProperties(props);
        }
    }

    /// <summary>Raises the text input event with the given text.</summary>
    /// <param name="text">The input text.</param>
    public void DoTextInputCore(ReadOnlySpan<char> text)
    {
        DoTextInput(text);
    }

    private static SDL_PropertiesID CreateProperties(ViewSetting setting)
    {
        SDL_PropertiesID props = SDL_CreateProperties();
        if (props == 0)
        {
            throw new Exception("Failed to create SDL properties");
        }

        if (setting.IsBorderless)
        {
            SDL_SetBooleanProperty(props, SDL_PROP_WINDOW_CREATE_BORDERLESS_BOOLEAN, true);
        }

        if (setting.IsTransparent)
        {
            SDL_SetBooleanProperty(props, SDL_PROP_WINDOW_CREATE_TRANSPARENT_BOOLEAN, true);
        }

        //size
        SDL_SetNumberProperty(props, SDL_PROP_WINDOW_CREATE_WIDTH_NUMBER, setting.Width);
        SDL_SetNumberProperty(props, SDL_PROP_WINDOW_CREATE_HEIGHT_NUMBER, setting.Height);

        return props;

    }

    public override Task<string[]> OpenFilePickerAsync(string? defaultPath, bool allowMultiple, params ReadOnlySpan<DialogFileFilter> filters)
    {
        defaultPath ??= Environment.CurrentDirectory;
        TaskCompletionSource<string[]> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Sdl3FilePickerContext context = Sdl3FilePickerContext.Create(filters, tcs);

        Span<byte> defaultPathBytes = stackalloc byte[Encoding.UTF8.GetByteCount(defaultPath) + 1];
        Encoding.UTF8.GetBytes(defaultPath, defaultPathBytes);
        defaultPathBytes[defaultPathBytes.Length - 1] = 0;

        SDL_ShowOpenFileDialog(&DialogFileCallback, (nint)context.Handle, _window, context.NativeFilters, context.NativeFiltersCount, defaultPathBytes, allowMultiple);

        return tcs.Task;
    }

    public override Task<string[]> OpenFolderPickerAsync(string? defaultPath, bool allowMultiple)
    {
        defaultPath ??= Environment.CurrentDirectory;
        TaskCompletionSource<string[]> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Sdl3FilePickerContext context = Sdl3FilePickerContext.Create(ReadOnlySpan<DialogFileFilter>.Empty, tcs);

        Span<byte> defaultPathBytes = stackalloc byte[Encoding.UTF8.GetByteCount(defaultPath) + 1];
        Encoding.UTF8.GetBytes(defaultPath, defaultPathBytes);
        defaultPathBytes[defaultPathBytes.Length - 1] = 0;

        SDL_ShowOpenFolderDialog(&DialogFileCallback, (nint)context.Handle, _window, defaultPathBytes, allowMultiple);

        return tcs.Task;
    }

    public override Task<string[]> OpenSaveFilePickerAsync(string? defaultPath, params ReadOnlySpan<DialogFileFilter> filters)
    {
        defaultPath ??= Environment.CurrentDirectory;
        TaskCompletionSource<string[]> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Sdl3FilePickerContext context = Sdl3FilePickerContext.Create(filters, tcs);

        Span<byte> defaultPathBytes = stackalloc byte[Encoding.UTF8.GetByteCount(defaultPath) + 1];
        Encoding.UTF8.GetBytes(defaultPath, defaultPathBytes);
        defaultPathBytes[defaultPathBytes.Length - 1] = 0;

        SDL_ShowSaveFileDialog(&DialogFileCallback, (nint)context.Handle, _window, context.NativeFilters, context.NativeFiltersCount, defaultPathBytes);

        return tcs.Task;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private unsafe static void DialogFileCallback(nint userdata, byte** fileList, int filter)
    {
        if (userdata == 0)
        {
            return;
        }

        GCHandle handle = GCHandle.FromIntPtr(userdata);
        if (handle.Target is not Sdl3FilePickerContext context)
        {
            return;
        }

        try
        {
            if (fileList == null)
            {
                context.Completion.TrySetException(new Exception(SDL_GetError() ?? "SDL file dialog error"));
                return;
            }

            List<string> results = new List<string>(4);
            int idx = 0;
            while (true)
            {
                byte* entry = fileList[idx];
                if (entry == null)
                {
                    break;
                }
                string? path = Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry));
                if (path != null)
                {
                    results.Add(path);
                }
                idx++;
            }

            context.Completion.TrySetResult(results.ToArray());
        }
        catch (Exception e)
        {
            context.Completion.TrySetException(e);
        }
        finally
        {
            context.Cleanup();
        }
    }


    [LibraryImport("kernel32")]
    private static partial nint GetModuleHandleW(ushort* lpModuleName);
}
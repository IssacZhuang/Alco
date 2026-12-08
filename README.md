# Alco

Alco is a high-performance game engine designed for optimal CPU and GPU utilization. It's built with .NET 10.0 and provides a comprehensive set of tools and libraries for game development.

> **Note:** Alco is currently developed as a custom engine for an independent game project. Pull requests and issues are temporarily not accepted while the engine remains tightly coupled to the game project.

## Features

- Windows only; Linux and macOS are untested
- Native GPU backends: Vulkan 1.4, Vulkan 1.2 Compact (descriptor indexing), Direct3D 12, and Metal, plus a virtual NoGPU backend for headless testing
- Bindless rendering with descriptor heaps and vertex pulling; no per-draw descriptor sets or vertex buffer bindings
- Render graph, material system, and reflection-driven pipeline creation
- Runtime Slang shader compilation to SPIR-V, DXIL, MSL, and MetalLib, with reflection and disk caches
- Deferred and forward PBR rendering with cascaded and far shadows, clustered local lights, screen-space reflections, volumetric clouds and light, auto exposure, bloom, FXAA, and tonemapping
- Voxel Cone Tracing Global Illumination (SVOGI-style clipmap voxel GI with temporal accumulation)
- GPU particle system and ribbon trails (2D and 3D)
- High performance math and spatial implementation
- Audio system (via OpenAL Soft)
- Input/Output handling
- GUI framework
- Asset management (both async and concurrent loading are supported)
- Auto memory management
- GPU texture compression (BC7 and legacy BC formats)

## Project Structure

- **Src/** - Engine source code
- **Sandbox/** - Example applications
- **Test/** - Unit and integration tests
- **Benchmark/** - Performance benchmarks
- **Docs/** - Documentation
- **Tool/** - Development tools
- **Editor/** - Engine editor

Rendering-related modules:

- **Alco.Graphics** - GPU abstraction and rendering runtime: native backends, bindless heaps, render graph, materials, and the Slang shader compiler
- **Alco.Rendering** - Asset pipeline, 2D sprite/text rendering, and shared render graph passes (auto exposure, bloom, FXAA, tonemapping)
- **Alco.World3D** - 3D PBR renderer: deferred and forward passes, shadows, clustered local lights, screen-space reflections, volumetric clouds, and voxel GI
- **Alco.Effects** - GPU particle and ribbon-trail systems

See [AGENTS.md](AGENTS.md) for detailed project structure, coordinate system, and coding standards.

## Examples

The `Sandbox/` directory contains numerous examples demonstrating various engine features including rendering, UI, audio, asset loading, and more.

## Getting Started

1. Clone the repository
2. Add a project reference to `Alco.Engine` (and other required modules) in your own game

You can also include it as a git submodule if preferred.

## Requirements

- .NET 10.0 SDK
- Visual Studio 2022 or compatible IDE

## Credits

### Third-Party Libraries

- [Silk.NET](https://github.com/dotnet/Silk.NET): OpenAL audio
- [Vortice.Vulkan](https://github.com/amerkoleci/Vortice.Vulkan): Vulkan binding API style reference
- [SharpMetal](https://github.com/IsaacMarovitz/SharpMetal): Metal binding API style reference
- [NoGraphicsAPI](https://github.com/sebbbi/NoGraphicsAPI): bindless and vertex-pulling graphics API design reference
- [Slang](https://github.com/shader-slang/slang): runtime shader compilation to SPIR-V, DXIL, MSL, and MetalLib (patched fork; see [THIRD_PARTY_NOTICES](Src/Alco.Graphics/THIRD_PARTY_NOTICES.md))
- [DirectX Shader Compiler](https://github.com/microsoft/DirectXShaderCompiler): DXIL generation and validation used by Slang on Windows
- [SharpAstro.Fonts](https://github.com/SharpAstro/Fonts.Lib): TrueType font parsing
- [System.IO.Hashing](https://www.nuget.org/packages/System.IO.Hashing): High-performance hashing
- [StbSharp](https://github.com/StbSharp): Image and font processing (embedded as source code and modified)
- [ImGui](https://github.com/ocornut/imgui): Immediate Mode Graphical User Interface
- [ImGui.NET](https://github.com/ImGuiNET/ImGui.NET): ImGui binding for .NET (embedded as source code and modified)
- [ImGuizmo](https://github.com/CedricGuillemet/ImGuizmo): Algorithm reference for the built-in C# manipulation gizmo (Src/Alco.ImGUI/Gizmo, no longer a runtime dependency)

All external libraries are used under their respective licenses, primarily MIT License.

### Algorithm References

- The Global Illumination system (Voxel Cone Tracing / SVOGI) references the algorithm design and parameter choices of CRYENGINE 5's SVOTI (Sparse Voxel Octree Total Illumination).
- The SPIR-V reflection and bytecode parsing module (`Src/Alco.Graphics/Spirv/`) is a pure-managed C# reimplementation referencing [SPIRV-Reflect](https://github.com/KhronosGroup/SPIRV-Reflect) by Khronos Group.

## Notice

- Alco is purpose-built for an independent game project and is primarily driven by its specific requirements.
- **Pull requests and issues are temporarily not accepted** while the engine remains tightly coupled to the game project.
- APIs, architecture, and features may change frequently without notice or backward compatibility guarantees.
- Feel free to fork and modify for your own use under the terms of the MIT License.

## License

[MIT License](LICENSE)
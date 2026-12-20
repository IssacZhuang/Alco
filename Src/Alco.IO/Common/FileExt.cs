namespace Alco.IO;

/// <summary>
/// Defines the file extension constants used by the asset system.
/// </summary>
public static class FileExt
{
    /// <summary>The compiled shader binary asset extension (<c>.scb</c>).</summary>
    public const string ShaderBinary = ".scb";
    public const string ShaderSlang = ".slang";
    public const string ShaderGLSL = ".glsl";
    public const string ShaderGLSLInclude = ".glslinc";
    public const string ShaderWGSL = ".wgsl";

    /// <summary>The asset package archive extension (<c>.vpkg</c>).</summary>
    public const string Package = ".vpkg";
    public const string Zip = ".zip";
    public const string Tar = ".tar";
    public const string TarGz = ".tar.gz";

    /// <summary>The compressed texture asset extension (<c>.ctex</c>).</summary>
    public const string TextureCompresed = ".ctex";

    public const string ImagePNG = ".png";
    public const string ImageJPG = ".jpg";
    public const string ImageBMP = ".bmp";
    public const string ImageTGA = ".tga";
    public const string ImageHDR = ".hdr";
    public const string ImageGIF = ".gif";
    public const string ImageDDS = ".dds";
    /// <summary>The Scalable Vector Graphics image asset extension (<c>.svg</c>).</summary>
    public const string ImageSVG = ".svg";

    /// <summary>The plain text file extension (<c>.txt</c>).</summary>
    public const string Text = ".txt";
    public const string TextCSV = ".csv";
    public const string TextJSON = ".json";
    public const string TextJSONC = ".jsonc";
    public const string TextXML = ".xml";
    public const string TextYAML = ".yaml";
    public const string TextYML = ".yml";
    public const string TextMD = ".md";
    public const string TextINI = ".ini";
    public const string TextTOML = ".toml";
    

    /// <summary>The marker extension appended to imported external assets (<c>.imported</c>).</summary>
    public const string Imported = ".imported";

    /// <summary>The TrueType font file extension (<c>.ttf</c>).</summary>
    public const string FontTrueType = ".ttf";

    /// <summary>The WAV audio file extension (<c>.wav</c>).</summary>
    public const string AudioWav = ".wav";
    public const string AudioOgg = ".ogg";
    public const string AudioMp3 = ".mp3";
    public const string AudioFlac = ".flac";
    public const string AudioAiff = ".aiff";

    /// <summary>The Wavefront OBJ model file extension (<c>.obj</c>).</summary>
    public const string ModelOBJ = ".obj";
    public const string ModelGLTF = ".gltf";
    public const string ModelGLB = ".glb";

    /// <summary>The material asset extension (<c>.amat</c>).</summary>
    public const string Material = ".amat";

    /// <summary>The render node factory asset extension (<c>.rnfact</c>).</summary>
    public const string RenderNodeFactory = ".rnfact";

    /// <summary>The Adobe/Iridas 3D color LUT asset extension (<c>.cube</c>).</summary>
    public const string LutCube = ".cube";

    /// <summary>The sidecar metadata file extension (<c>.meta</c>).</summary>
    public const string Meta = ".meta";
}
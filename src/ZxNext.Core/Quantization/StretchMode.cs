namespace ZxNext.Core.Quantization;

/// <summary>How a source image's brightness range is stretched to 0..255 before Next colour matching.</summary>
public enum StretchMode
{
    /// <summary>No stretch.</summary>
    Off,

    /// <summary>One range for R, G and B together: hues stay, the image only gets brighter.</summary>
    Together,

    /// <summary>Each channel stretched on its own: more colours, hues shift.</summary>
    PerChannel
}

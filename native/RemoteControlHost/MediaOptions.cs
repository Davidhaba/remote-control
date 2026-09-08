namespace RemoteControlHost;

public sealed record MediaOptions
{
    public string FfmpegPath { get; init; } = "ffmpeg";
    public int Fps { get; init; } = 60;
    public int BitrateKbps { get; init; } = 8000;
    public int MaxWidth { get; init; } = 1920;
    public int MaxHeight { get; init; } = 1080;
    public int OutputIndex { get; init; }
    public string Encoder { get; init; } = "auto";
    public string? PreferredCapture { get; init; }
    public bool TestSource { get; init; }
    public int TestDropEvery { get; init; }
    public int StartupTimeoutSeconds { get; init; } = 6;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(FfmpegPath)) throw new ArgumentException("FFmpeg path cannot be empty.");
        if (Fps is not (15 or 30 or 60)) throw new ArgumentException("FPS must be 15, 30 or 60.");
        if (BitrateKbps is < 500 or > 100000) throw new ArgumentException("Video bitrate must be 500–100000 kbps.");
        if (MaxWidth is < 320 or > 3840 || MaxWidth % 2 != 0) throw new ArgumentException("Maximum width must be an even number from 320 to 3840.");
        if (MaxHeight is < 180 or > 2160 || MaxHeight % 2 != 0) throw new ArgumentException("Maximum height must be an even number from 180 to 2160.");
        if (OutputIndex < 0) throw new ArgumentException("Display index cannot be negative.");
        if (PreferredCapture is not (null or "test" or "ddagrab" or "ddagrab-cpu-scale" or "gdigrab")) throw new ArgumentException("Unknown preferred capture path.");
        if (TestDropEvery != 0 && (!TestSource || TestDropEvery < 10)) throw new ArgumentException("Artificial packet loss requires --test-source and an interval of at least 10 packets.");
        if (StartupTimeoutSeconds is < 1 or > 30) throw new ArgumentException("Capture startup timeout must be 1–30 seconds.");
        if (Encoder is not ("auto" or "nvenc" or "qsv" or "amf" or "mf" or "software" or "h264_nvenc" or "h264_qsv" or "h264_amf" or "h264_mf" or "libx264"))
            throw new ArgumentException("Encoder must be auto, nvenc, qsv, amf, mf or software.");
    }
}

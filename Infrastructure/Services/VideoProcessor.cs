using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Entities.Exceptions;
using Microsoft.Extensions.Options;
using Service.Contracts;
using SkiaSharp;

namespace Service;

public sealed class VideoProcessor(IOptions<VideoUploadOptions> options) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(options.Value.MaximumConcurrentProcesses);
    private const int PosterLongEdge = 768;

    public async Task<(InspectedImage Metadata, byte[] Poster)> ProcessAsync(string path, CancellationToken token)
    {
        await _slots.WaitAsync(token);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(options.Value.ProcessingTimeoutSeconds));
        try
        {
            var container = await ReadContainerAsync(path, budget.Token);
            string[] demuxer = container == "mp4"
                ? ["-f", "mov", "-enable_drefs", "0", "-use_absolute_path", "0"]
                : ["-f", "matroska"];
            string[] input =
            [
                "-threads", "1", "-max_pixels", options.Value.MaximumFramePixels.ToString(CultureInfo.InvariantCulture),
                "-max_alloc", "134217728", "-max_streams", "8", "-protocol_whitelist", "file",
                "-format_whitelist", "mov,matroska,webm", .. demuxer, "-i", path
            ];
            var json = await RunAsync("ffprobe", [
                "-v", "quiet", .. input, "-show_entries",
                "format=duration:stream=codec_type,codec_name,pix_fmt,width,height,sample_aspect_ratio:stream_disposition=attached_pic:stream_side_data=rotation",
                "-of", "json"
            ], 32 * 1024, budget.Token);
            using var probe = JsonDocument.Parse(json);
            var metadata = InspectStreams(probe.RootElement, container);
            var scale = Math.Min(1d, (double)PosterLongEdge / Math.Max(metadata.Width, metadata.Height));
            var width = Math.Max(1, (int)Math.Round(metadata.Width * scale));
            var height = Math.Max(1, (int)Math.Round(metadata.Height * scale));
            var jpeg = await ExtractFrameAsync(input, width, height, 0, budget.Token);
            if (IsDarkPoster(jpeg))
            {
                var duration = probe.RootElement.TryGetProperty("format", out var format)
                    ? ReadString(format, "duration")
                    : null;
                double[] sampleTimes = double.TryParse(duration, CultureInfo.InvariantCulture, out var seconds) &&
                                       double.IsFinite(seconds) && seconds > 0
                    ? [Math.Min(1, seconds / 4), seconds / 2, seconds * 0.8]
                    : [1, 4, 0.1];
                foreach (var time in sampleTimes)
                {
                    try
                    {
                        var candidate = await ExtractFrameAsync(input, width, height, time, budget.Token);
                        if (candidate.Length == 0 || IsDarkPoster(candidate)) continue;
                        return (metadata, candidate);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // The first frame already validated. Keep it when the sampling budget runs out.
                        break;
                    }
                    catch (ImageUploadValidationError)
                    {
                        // Some clips decode from the beginning but cannot seek to a later frame.
                        break;
                    }
                }
            }

            return (metadata, jpeg);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ImageUploadValidationError("The clip took too long to inspect or decode.");
        }
        finally
        {
            _slots.Release();
        }
    }

    private static Task<byte[]> ExtractFrameAsync(string[] input, int width, int height, double seconds,
        CancellationToken token)
    {
        string[] seek = seconds > 0 ? ["-ss", seconds.ToString("F6", CultureInfo.InvariantCulture)] : [];
        return RunAsync("ffmpeg", [
            "-v", "quiet", "-nostdin", .. seek, .. input, "-map", "0:v:0",
            "-map_metadata", "-1", "-frames:v", "1", "-filter_threads", "1",
            "-vf", $"scale={width}:{height},setsar=1", "-threads", "1", "-c:v", "mjpeg", "-f", "image2pipe",
            "pipe:1"
        ], 4 * 1024 * 1024, token, allowEmptyOutput: seconds > 0);
    }

    public static bool IsDarkPoster(byte[] jpeg)
    {
        using var bitmap = SKBitmap.Decode(jpeg) ?? throw new ImageUploadValidationError("Invalid video poster.");
        var samples = 0;
        var visible = 0;
        for (var y = 0; y < bitmap.Height; y += Math.Max(1, bitmap.Height / 32))
        for (var x = 0; x < bitmap.Width; x += Math.Max(1, bitmap.Width / 32))
        {
            var color = bitmap.GetPixel(x, y);
            if (Math.Max(color.Red, Math.Max(color.Green, color.Blue)) > 32) visible++;
            samples++;
        }

        return visible * 100 < samples * 5;
    }

    private InspectedImage InspectStreams(JsonElement root, string container)
    {
        if (!root.TryGetProperty("streams", out var streams))
            throw new ImageUploadValidationError("No media streams were found.");
        JsonElement? video = null;
        var hasAudio = false;
        foreach (var stream in streams.EnumerateArray())
        {
            var codec = ReadString(stream, "codec_name");
            switch (ReadString(stream, "codec_type"))
            {
                case "video" when video is null:
                    if (container == "mp4" ? codec != "h264" : codec is not ("vp8" or "vp9"))
                        throw Unsupported($"Unsupported {container} video codec '{codec}'.");
                    if (stream.TryGetProperty("disposition", out var flags) &&
                        flags.TryGetProperty("attached_pic", out var pic) && pic.GetInt32() != 0)
                        throw Unsupported("A cover image cannot be used as a video stream.");
                    if (ReadString(stream, "pix_fmt") is not ("yuv420p" or "yuvj420p"))
                        throw Unsupported("Use 8-bit 4:2:0 video.");
                    video = stream;
                    break;
                case "audio" when !hasAudio:
                    if (codec != (container == "mp4" ? "aac" : "opus"))
                        throw Unsupported($"Unsupported {container} audio codec '{codec}'.");
                    hasAudio = true;
                    break;
                default:
                    throw Unsupported("Use one video track and at most one audio track.");
            }
        }

        if (video is not { } track)
            throw Unsupported("A video track is required.");
        int width = ReadInteger(track, "width"), height = ReadInteger(track, "height");
        if (width <= 0 || height <= 0 || (long)width * height > options.Value.MaximumFramePixels)
            throw new ImageUploadValidationError("The clip has invalid or oversized frame dimensions.");
        // Stored pixel dimensions can differ from the aspect ratio shown by a player.
        if (ReadString(track, "sample_aspect_ratio") is { } ratio && ratio != "N/A" && ratio != "0:1")
        {
            var parts = ratio.Split(':');
            if (parts.Length != 2 || !uint.TryParse(parts[0], out var numerator) ||
                !uint.TryParse(parts[1], out var denominator) || numerator == 0 || denominator == 0)
                throw new ImageUploadValidationError("The clip has an invalid sample aspect ratio.");
            var displayWidth = Math.Max(1, Math.Round(width * (double)numerator / denominator));
            if (displayWidth * height > options.Value.MaximumFramePixels)
                throw new ImageUploadValidationError("The clip has oversized display dimensions.");
            width = (int)displayWidth;
        }

        if (track.TryGetProperty("side_data_list", out var sideData))
        {
            foreach (var side in sideData.EnumerateArray())
            {
                if (!side.TryGetProperty("rotation", out var rotation)) continue;
                var angle = rotation.GetInt32();
                if (angle % 90 != 0) throw Unsupported("Use a multiple of 90 degrees for display rotation.");
                if (angle % 180 != 0) (width, height) = (height, width);
                break;
            }
        }

        return new InspectedImage(width, height, "video/" + container, "." + container);
    }

    private static string? ReadString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) ? value.GetString() : null;

    private static int ReadInteger(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static UnsupportedVideoFormatException Unsupported(string reason)
        => new($"{reason} Accepted formats: MP4 (H.264, optional AAC) and WebM (VP8 or VP9, optional Opus).");

    private static async Task<string> ReadContainerAsync(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        if (file.Length == 0) throw new ImageUploadValidationError("The video file is empty.");
        var header = new byte[Math.Min(file.Length, 4096)];
        await file.ReadExactlyAsync(header, token);
        if (header.Length >= 16 && header.AsSpan(4, 4).SequenceEqual("ftyp"u8))
        {
            if (IsMp4(header, file.Length)) return "mp4";
            throw Unsupported("Unsupported MP4 container brand.");
        }

        if (header.Length >= 5 && BinaryPrimitives.ReadUInt32BigEndian(header) == 0x1A45DFA3 &&
            IsWebM(header.AsSpan(4)))
            return "webm";
        throw Unsupported("Unrecognized video container.");
    }

    private static bool IsMp4(ReadOnlySpan<byte> header, long fileLength)
    {
        ulong boxSize = BinaryPrimitives.ReadUInt32BigEndian(header);
        var brandsOffset = 8;
        if (boxSize == 1)
        {
            boxSize = BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
            brandsOffset = 16;
        }
        else if (boxSize == 0) boxSize = (ulong)fileLength;

        if (boxSize < (ulong)(brandsOffset + 8) || boxSize > (ulong)fileLength || boxSize % 4 != 0)
            return false;
        var box = header[..(int)Math.Min(boxSize, (ulong)header.Length)];
        var majorBrand = Encoding.ASCII.GetString(box.Slice(brandsOffset, 4));
        if (majorBrand == "qt  " || majorBrand.StartsWith("3g", StringComparison.Ordinal))
            return false;
        if (IsMp4Brand(majorBrand)) return true;

        // Skip the minor version and inspect only complete compatible brands inside ftyp.
        for (var offset = brandsOffset + 8; offset + 4 <= box.Length; offset += 4)
        {
            if (IsMp4Brand(Encoding.ASCII.GetString(box.Slice(offset, 4)))) return true;
        }

        return false;
    }

    private static bool IsMp4Brand(string brand)
        => brand is "isom" or "mp41" or "mp42" or "avc1" or "M4V " or "dash" or "MSNV" ||
           brand.StartsWith("iso", StringComparison.Ordinal) && char.IsAsciiDigit(brand[3]);

    // Matroska and WebM share FFmpeg's demuxer. Read DocType (0x4282) from the bounded EBML header.
    private static bool IsWebM(ReadOnlySpan<byte> data)
    {
        if (!TryReadVint(ref data, true, out var headerSize) || headerSize > data.Length) return false;
        data = data[..headerSize];
        while (!data.IsEmpty)
        {
            if (!TryReadVint(ref data, false, out var id) || !TryReadVint(ref data, true, out var size) ||
                size > data.Length) return false;
            if (id == 0x4282) return data[..size].SequenceEqual("webm"u8);
            data = data[size..];
        }

        return false;
    }

    private static bool TryReadVint(ref ReadOnlySpan<byte> data, bool stripMarker, out int value)
    {
        value = 0;
        if (data.IsEmpty || data[0] == 0) return false;
        var marker = 0x80;
        var length = 1;
        while ((data[0] & marker) == 0)
        {
            marker >>= 1;
            length++;
        }

        if (length > data.Length) return false;
        long number = stripMarker ? data[0] & (marker - 1) : data[0];
        for (var i = 1; i < length; i++)
        {
            number = (number << 8) | data[i];
            if (number > int.MaxValue) return false;
        }

        value = (int)number;
        data = data[length..];
        return true;
    }

    private static async Task<byte[]> RunAsync(string executable, string[] arguments, int outputLimit,
        CancellationToken token, bool allowEmptyOutput = false)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        using var process =
            Process.Start(info) ?? throw new InvalidOperationException($"Could not start {executable}.");
        try
        {
            using var output = new MemoryStream();
            var chunk = new byte[8192];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(chunk, token)) > 0)
            {
                if (output.Length + count > outputLimit)
                    throw new ImageUploadValidationError("Video processor output exceeded its limit.");
                output.Write(chunk, 0, count);
            }

            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0 || (!allowEmptyOutput && output.Length == 0))
                throw new ImageUploadValidationError("The uploaded clip could not be inspected or decoded.");
            return output.ToArray();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    public void Dispose() => _slots.Dispose();
}
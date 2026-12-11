using System.Text;
using Application.Features.Videos.UploadVideo;
using Entities.Exceptions;
using Entities.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Service;
using Service.Contracts;

namespace GallerySiteBackend;

internal sealed class VideoMultipartReader(IImageStorage storage, ILogger logger) : IAsyncDisposable
{
    private string? temporaryPath;

    public async Task<Command> ReadAsync(HttpRequest request, CancellationToken token)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 128 } boundary)
            throw Invalid("A multipart boundary of up to 128 characters is required.");
        var reader = new MultipartReader(boundary, request.Body);
        var tags = new List<string>();
        bool? isPrivate = null;
        AiUsageClassification? aiUsage = null;
        string? author = null;
        string? description = null;
        var sectionCount = 0;
        try
        {
            while (await reader.ReadNextSectionAsync(token) is { } section)
            {
                if (++sectionCount > 32 ||
                    !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ||
                    !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase))
                    throw Invalid("Invalid multipart form section.");
                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value?.ToLowerInvariant();
                if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                {
                    if (name != "videofile" || temporaryPath is not null)
                        throw Invalid("Exactly one videoFile is required.");
                    using var file = new LimitedVideoStream(section.Body);
                    temporaryPath = await storage.SaveTemporaryAsync(file, token);
                    if (file.BytesRead == 0) throw Invalid("The uploaded file is empty.");
                    continue;
                }

                var value = await ReadFieldAsync(section.Body, token);
                switch (name)
                {
                    case "tags":
                        tags.Add(value);
                        break;
                    case "author" when author is null:
                        author = value;
                        break;
                    case "description" when description is null:
                        description = value;
                        break;
                    case "isprivate" when isPrivate is null && bool.TryParse(value, out var parsed):
                        isPrivate = parsed;
                        break;
                    case "aiusage" when aiUsage is null && !value.Contains(',') &&
                                        Enum.TryParse<AiUsageClassification>(value, true, out var classification):
                        aiUsage = classification;
                        break;
                    default:
                        throw Invalid("Unexpected, duplicate or invalid multipart field.");
                }
            }
        }
        catch (InvalidDataException)
        {
            throw Invalid("Malformed multipart form.");
        }
        catch (IOException exception) when (exception.Message.StartsWith("Unexpected end of Stream",
                                                StringComparison.OrdinalIgnoreCase))
        {
            throw Invalid("Incomplete multipart form.");
        }

        if (temporaryPath is null) throw Invalid("A videoFile is required.");
        return new Command(temporaryPath, tags, isPrivate ?? false, aiUsage ?? AiUsageClassification.Unknown, author,
            description);
    }

    private static ImageUploadValidationError Invalid(string message) => new(message);

    private static async Task<string> ReadFieldAsync(Stream source, CancellationToken token)
    {
        var buffer = new byte[4097];
        var read = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        if (read == buffer.Length) throw Invalid("Multipart fields may not exceed 4096 bytes.");
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    public async ValueTask DisposeAsync()
    {
        if (temporaryPath is null) return;
        try
        {
            await storage.DeleteTemporaryAsync(temporaryPath, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Video temporary cleanup failed for {Path}", temporaryPath);
        }
    }

    // Restrict the underlying read to the remaining quota plus one byte, independent of Content-Length.
    private sealed class LimitedVideoStream(Stream source) : Stream
    {
        public long BytesRead { get; private set; }

        private int NextReadSize(int requested) =>
            (int)Math.Min(requested, VideoUploadOptions.MaximumFileBytes + 1 - BytesRead);

        private int Count(int read)
        {
            BytesRead += read;
            if (BytesRead > VideoUploadOptions.MaximumFileBytes) throw new VideoUploadTooLargeException();
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            => Count(await source.ReadAsync(buffer[..NextReadSize(buffer.Length)], token));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
            => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            Count(source.Read(buffer, offset, NextReadSize(count)));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
namespace Entities.Exceptions;

public sealed class UnsupportedVideoFormatException(string message) : Exception(message);

public sealed class VideoUploadTooLargeException() : Exception("Video size may not exceed 150,000,000 bytes.");

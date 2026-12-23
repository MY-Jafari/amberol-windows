using System;
using System.IO;
using TagLib;

namespace AmberolWpf.Services
{
    /// <summary>
    /// Opens audio tags even when the file extension does not match the real container
    /// (for example M4A/MP4 audio downloaded with a .mp3 extension).
    /// </summary>
    public static class AudioTagReader
    {
        public static readonly string[] SupportedExtensions =
        {
            ".mp3", ".wav", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wma"
        };

        public static bool IsSupportedExtension(string path)
        {
            string ext = Path.GetExtension(path);
            foreach (var supported in SupportedExtensions)
            {
                if (string.Equals(ext, supported, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static TagLib.File CreateTagFile(string filePath)
        {
            Exception? firstError = null;
            try
            {
                return TagLib.File.Create(filePath);
            }
            catch (Exception ex)
            {
                firstError = ex;
            }

            string? detectedExt = DetectContainerExtension(filePath);
            if (detectedExt != null &&
                !detectedExt.Equals(Path.GetExtension(filePath), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var abstraction = new RenamedFileAbstraction(
                        filePath,
                        Path.ChangeExtension(filePath, detectedExt));
                    return TagLib.File.Create(abstraction, null, ReadStyle.Average);
                }
                catch
                {
                    // Fall through and throw the original error below.
                }
            }

            throw firstError!;
        }

        /// <summary>
        /// Sniffs the container signature and returns the extension TagLib should use for it.
        /// </summary>
        public static string? DetectContainerExtension(string filePath)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                Span<byte> header = stackalloc byte[16];
                int read = fs.Read(header);
                if (read < 4) return null;

                // ISO Base Media File Format: [size][ftyp...] (M4A/MP4)
                if (read >= 12 &&
                    header[4] == (byte)'f' && header[5] == (byte)'t' &&
                    header[6] == (byte)'y' && header[7] == (byte)'p')
                {
                    return ".m4a";
                }

                // FLAC
                if (header[0] == (byte)'f' && header[1] == (byte)'L' &&
                    header[2] == (byte)'a' && header[3] == (byte)'C')
                {
                    return ".flac";
                }

                // Ogg (Vorbis / Opus)
                if (header[0] == (byte)'O' && header[1] == (byte)'g' &&
                    header[2] == (byte)'g' && header[3] == (byte)'S')
                {
                    return ContainsAscii(filePath, 0, 128, "OpusHead") ? ".opus" : ".ogg";
                }

                // RIFF/WAVE
                if (header[0] == (byte)'R' && header[1] == (byte)'I' &&
                    header[2] == (byte)'F' && header[3] == (byte)'F')
                {
                    return ".wav";
                }

                // ASF/WMA
                if (header[0] == 0x30 && header[1] == 0x26 &&
                    header[2] == 0xB2 && header[3] == 0x75)
                {
                    return ".wma";
                }

                // MP3 with ID3 tag or raw MPEG frame sync
                if ((header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3') ||
                    (header[0] == 0xFF && (header[1] & 0xE0) == 0xE0))
                {
                    return ".mp3";
                }
            }
            catch
            {
                // Unreadable files are handled by the caller.
            }
            return null;
        }

        private static bool ContainsAscii(string filePath, int offset, int length, string ascii)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fs.Position = offset;
                byte[] buffer = new byte[length];
                int read = fs.Read(buffer, 0, buffer.Length);
                for (int i = 0; i <= read - ascii.Length; i++)
                {
                    bool match = true;
                    for (int j = 0; j < ascii.Length; j++)
                    {
                        if (buffer[i + j] != (byte)ascii[j])
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match) return true;
                }
            }
            catch { }
            return false;
        }

        private sealed class RenamedFileAbstraction : TagLib.File.IFileAbstraction
        {
            private readonly string _realPath;

            public string Name { get; }

            public RenamedFileAbstraction(string realPath, string displayName)
            {
                _realPath = realPath;
                Name = displayName;
            }

            public Stream ReadStream =>
                new FileStream(_realPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

            public Stream WriteStream =>
                new FileStream(_realPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

            public void CloseStream(Stream stream)
            {
                stream?.Dispose();
            }
        }
    }
}

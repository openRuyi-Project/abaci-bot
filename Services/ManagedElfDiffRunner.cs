using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using abaci_bot.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace abaci_bot.Services;

/// <summary>
/// Pure managed C# runner for binary ABI analysis by extracting RPM payloads
/// and inspecting ELF dynamic symbols (.dynsym) and SONAMEs (.dynamic).
/// Fallback workaround when native abipkgdiff is unavailable.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope and Limitations:</b><br />
/// This runner performs symbol-level comparison (exported symbols, types, bindings, SONAME).
/// It does not parse DWARF debuginfo and cannot detect struct layout or member offset changes.
/// </para>
/// <para>
/// For full binary compatibility analysis with DWARF type verification, run in a supported environment with Tier 1 Native Libabigail (<c>abipkgdiff</c>).
/// See <see href="https://github.com/openRuyi-Project/abaci-bot/blob/master/docs/internals/abi-compliance.md#5-abi-engine-tiers-and-operational-guidelines"/>.
/// </para>
/// </remarks>
public class ManagedElfDiffRunner : IAbiDiffRunner
{
    private readonly ILogger<ManagedElfDiffRunner>? _logger;
    private readonly AbiComplianceOptions _options;

    public ManagedElfDiffRunner()
        : this(null, null)
    {
    }

    public ManagedElfDiffRunner(
        IOptions<AbiComplianceOptions>? options,
        ILogger<ManagedElfDiffRunner>? logger = null)
    {
        _options = options?.Value ?? new AbiComplianceOptions();
        _logger = logger;
    }

    public ManagedElfDiffRunner(ILogger<ManagedElfDiffRunner>? logger)
        : this(null, logger)
    {
    }

    public virtual Task<AbiDiffResult> RunDiffAsync(string oldRpmPath, string newRpmPath, CancellationToken ct = default)
        => RunDiffAsync(oldRpmPath, newRpmPath, null, null, ct);

    public virtual async Task<AbiDiffResult> RunDiffAsync(
        string oldRpmPath,
        string newRpmPath,
        string? oldDebuginfoPath,
        string? newDebuginfoPath,
        CancellationToken ct = default)
    {
        if (!File.Exists(oldRpmPath) || !File.Exists(newRpmPath))
        {
            return new AbiDiffResult(
                Succeeded: false,
                HasAbiChange: false,
                IsBreakingChange: false,
                Details: string.Empty,
                ErrorMessage: $"Target RPM file not found: old='{oldRpmPath}', new='{newRpmPath}'");
        }

        var hasDebuginfo = !string.IsNullOrWhiteSpace(oldDebuginfoPath) || !string.IsNullOrWhiteSpace(newDebuginfoPath);
        if (hasDebuginfo)
        {
            _logger?.LogDebug("Managed ELF runner operates on binary symbol tables (.dynsym); debuginfo packages are ignored.");
        }

        try
        {
            var oldLibraries = await ExtractSharedLibrariesAsync(oldRpmPath, _options.MaxTotalPayloadBytes, ct);
            var newLibraries = await ExtractSharedLibrariesAsync(newRpmPath, _options.MaxTotalPayloadBytes, ct);

            var diffResult = CompareLibraries(oldLibraries, newLibraries);
            if (diffResult.IsIncomplete)
            {
                var prefix = hasDebuginfo
                    ? "[Incomplete Check: Debuginfo was supplied but managed runner only performs symbol-level comparison without DWARF type layout validation] "
                    : "[Incomplete Check: Managed runner performed symbol-only comparison; type-level ABI changes may be undetected] ";
                diffResult = diffResult with
                {
                    Details = prefix + diffResult.Details
                };
            }
            return diffResult;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Managed ELF ABI analysis failed for '{Old}' vs '{New}'", oldRpmPath, newRpmPath);
            return new AbiDiffResult(
                Succeeded: false,
                HasAbiChange: false,
                IsBreakingChange: false,
                Details: string.Empty,
                ErrorMessage: $"Managed ELF analysis error: {ex.Message}");
        }
    }

    internal static AbiDiffResult CompareLibraries(
        IReadOnlyDictionary<string, ParsedSharedLibrary> oldLibs,
        IReadOnlyDictionary<string, ParsedSharedLibrary> newLibs)
    {
        if (oldLibs.Count == 0 && newLibs.Count == 0)
        {
            return new AbiDiffResult(
                Succeeded: true,
                HasAbiChange: false,
                IsBreakingChange: false,
                Details: "[Managed ELF Engine] No shared libraries (*.so) found in compared RPM packages.");
        }

        var details = new StringBuilder();
        details.AppendLine("[Managed ELF Engine] Binary comparison summary:");

        var isBreaking = false;
        var hasChange = false;

        foreach (var (oldKey, oldLib) in oldLibs)
        {
            // Match in newLibs: first by SONAME, then by library base name / key
            ParsedSharedLibrary? matchedNewLib = null;
            if (!string.IsNullOrEmpty(oldLib.Soname))
            {
                matchedNewLib = newLibs.Values.FirstOrDefault(l => string.Equals(l.Soname, oldLib.Soname, StringComparison.Ordinal));
            }
            if (matchedNewLib == null && newLibs.TryGetValue(oldKey, out var byKey))
            {
                matchedNewLib = byKey;
            }

            if (matchedNewLib == null)
            {
                isBreaking = true;
                details.AppendLine(CultureInfo.InvariantCulture, $"* Breaking: Library '{oldKey}' (SONAME '{oldLib.Soname}') was removed.");
                continue;
            }

            // Check SONAME change
            if (!string.IsNullOrEmpty(oldLib.Soname) &&
                !string.IsNullOrEmpty(matchedNewLib.Soname) &&
                !string.Equals(oldLib.Soname, matchedNewLib.Soname, StringComparison.Ordinal))
            {
                isBreaking = true;
                details.AppendLine(CultureInfo.InvariantCulture, $"* Breaking: SONAME changed from '{oldLib.Soname}' to '{matchedNewLib.Soname}' for '{oldKey}'.");
            }

            // Check exported symbol differences
            var missingSymbols = oldLib.ExportedSymbols.Except(matchedNewLib.ExportedSymbols, StringComparer.Ordinal).ToList();
            var addedSymbols = matchedNewLib.ExportedSymbols.Except(oldLib.ExportedSymbols, StringComparer.Ordinal).ToList();

            if (missingSymbols.Count > 0)
            {
                isBreaking = true;
                var sample = string.Join(", ", missingSymbols.Take(5));
                if (missingSymbols.Count > 5) sample += $", ... (+{missingSymbols.Count - 5} more)";
                details.AppendLine(CultureInfo.InvariantCulture, $"* Breaking: {missingSymbols.Count} exported symbol(s) removed in '{oldKey}': {sample}");
            }

            if (addedSymbols.Count > 0)
            {
                hasChange = true;
                var sample = string.Join(", ", addedSymbols.Take(5));
                if (addedSymbols.Count > 5) sample += $", ... (+{addedSymbols.Count - 5} more)";
                details.AppendLine(CultureInfo.InvariantCulture, $"* ABI Change: {addedSymbols.Count} exported symbol(s) added in '{oldKey}': {sample}");
            }
        }

        // Check for completely new libraries added
        foreach (var (newKey, newLib) in newLibs)
        {
            var existsInOld = oldLibs.ContainsKey(newKey) ||
                (!string.IsNullOrEmpty(newLib.Soname) && oldLibs.Values.Any(l => string.Equals(l.Soname, newLib.Soname, StringComparison.Ordinal)));
            if (!existsInOld)
            {
                hasChange = true;
                details.AppendLine(CultureInfo.InvariantCulture, $"* ABI Change: New shared library added: '{newKey}' (SONAME '{newLib.Soname}').");
            }
        }

        if (isBreaking)
        {
            return new AbiDiffResult(
                Succeeded: true,
                HasAbiChange: true,
                IsBreakingChange: true,
                IsIncomplete: true,
                Details: "[Symbol-Only Managed Analysis] " + details.ToString().TrimEnd());
        }

        if (hasChange)
        {
            return new AbiDiffResult(
                Succeeded: true,
                HasAbiChange: true,
                IsBreakingChange: false,
                IsIncomplete: true,
                Details: "[Symbol-Only Managed Analysis] " + details.ToString().TrimEnd());
        }

        return new AbiDiffResult(
            Succeeded: true,
            HasAbiChange: false,
            IsBreakingChange: false,
            IsIncomplete: true,
            Details: "[Symbol-Only Managed Analysis] All shared libraries and exported symbols are identical (without DWARF type layout validation).");
    }

    internal sealed class RpmFileEntry
    {
        public string Path { get; }
        public int Mode { get; }
        public long Size { get; }
        public string? Digest { get; }

        public RpmFileEntry(string path, int mode, long size, string? digest)
        {
            Path = path;
            Mode = mode;
            Size = size;
            Digest = digest;
        }
    }

    internal sealed class RpmPackageMetadata
    {
        private const int RPMTAG_FILEMODES = 1030;
        private const int RPMTAG_FILESIZES = 1028;
        private const int RPMTAG_LONGFILESIZES = 5008;
        private const int RPMTAG_DIRINDEXES = 1116;
        private const int RPMTAG_BASENAMES = 1117;
        private const int RPMTAG_DIRNAMES = 1118;
        private const int RPMTAG_FILEDIGESTS = 1035;

        public IReadOnlyList<RpmFileEntry> Files { get; }

        public RpmPackageMetadata(IReadOnlyList<RpmFileEntry> files)
        {
            Files = files;
        }

        public static RpmPackageMetadata Parse(byte[] indexBytes, int nindex, byte[] data)
        {
            int[]? dirIndexes = null;
            string[]? baseNames = null;
            string[]? dirNames = null;
            int[]? fileModes = null;
            long[]? fileSizes = null;
            long[]? longFileSizes = null;
            string[]? fileDigests = null;

            for (var j = 0; j < nindex; j++)
            {
                var entryOffset = j * 16;
                if (entryOffset + 16 > indexBytes.Length)
                    break;

                var tag = BinaryPrimitives.ReadInt32BigEndian(indexBytes.AsSpan(entryOffset, 4));
                var type = BinaryPrimitives.ReadInt32BigEndian(indexBytes.AsSpan(entryOffset + 4, 4));
                var offset = BinaryPrimitives.ReadInt32BigEndian(indexBytes.AsSpan(entryOffset + 8, 4));
                var count = BinaryPrimitives.ReadInt32BigEndian(indexBytes.AsSpan(entryOffset + 12, 4));

                if (offset < 0 || offset >= data.Length || count <= 0 || count > 200_000)
                    continue;

                switch (tag)
                {
                    case RPMTAG_DIRINDEXES when type == 4 && (long)offset + (long)count * 4 <= data.Length:
                        dirIndexes = new int[count];
                        for (var k = 0; k < count; k++)
                            dirIndexes[k] = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset + k * 4, 4));
                        break;

                    case RPMTAG_FILEMODES when type == 3 && (long)offset + (long)count * 2 <= data.Length:
                        fileModes = new int[count];
                        for (var k = 0; k < count; k++)
                            fileModes[k] = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + k * 2, 2));
                        break;

                    case RPMTAG_FILESIZES when type == 4 && (long)offset + (long)count * 4 <= data.Length:
                        fileSizes = new long[count];
                        for (var k = 0; k < count; k++)
                            fileSizes[k] = (long)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + k * 4, 4));
                        break;

                    case RPMTAG_LONGFILESIZES when type == 5 && (long)offset + (long)count * 8 <= data.Length:
                        longFileSizes = new long[count];
                        for (var k = 0; k < count; k++)
                            longFileSizes[k] = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(offset + k * 8, 8));
                        break;

                    case RPMTAG_BASENAMES when (type == 8 || type == 6):
                        baseNames = ParseStringArray(data, offset, count);
                        break;

                    case RPMTAG_DIRNAMES when (type == 8 || type == 6):
                        dirNames = ParseStringArray(data, offset, count);
                        break;

                    case RPMTAG_FILEDIGESTS when (type == 8 || type == 6):
                        fileDigests = ParseStringArray(data, offset, count);
                        break;
                }
            }

            var files = new List<RpmFileEntry>();
            if (baseNames != null && baseNames.Length > 0)
            {
                for (var i = 0; i < baseNames.Length; i++)
                {
                    var dir = (dirIndexes != null && dirNames != null && i < dirIndexes.Length && dirIndexes[i] >= 0 && dirIndexes[i] < dirNames.Length)
                        ? dirNames[dirIndexes[i]]
                        : string.Empty;

                    var rawPath = (dir.TrimStart('/') + baseNames[i]).TrimStart('/');
                    var mode = fileModes != null && i < fileModes.Length ? fileModes[i] : 0;
                    if (mode == 0 && (rawPath.EndsWith(".so", StringComparison.OrdinalIgnoreCase) || rawPath.Contains(".so.", StringComparison.OrdinalIgnoreCase)))
                    {
                        mode = 0x81ED; // Default to standard regular executable file for shared libraries if fileModes tag is missing or truncated
                    }
                    var size = longFileSizes != null && i < longFileSizes.Length
                        ? longFileSizes[i]
                        : (fileSizes != null && i < fileSizes.Length ? fileSizes[i] : 0L);
                    var digest = fileDigests != null && i < fileDigests.Length ? fileDigests[i] : null;

                    files.Add(new RpmFileEntry(rawPath, mode, size, digest));
                }
            }

            return new RpmPackageMetadata(files);
        }

        private static string[] ParseStringArray(byte[] data, int offset, int count)
        {
            if (count <= 0 || count > 200_000 || offset < 0 || offset >= data.Length)
                return Array.Empty<string>();

            var result = new string[count];
            var cur = offset;
            for (var i = 0; i < count; i++)
            {
                if (cur >= data.Length)
                {
                    result[i] = string.Empty;
                    continue;
                }
                var nullIndex = Array.IndexOf(data, (byte)0, cur);
                if (nullIndex < 0)
                {
                    nullIndex = data.Length;
                }
                result[i] = Encoding.UTF8.GetString(data, cur, nullIndex - cur);
                cur = nullIndex + 1;
            }
            return result;
        }
    }

    /// <summary>
    /// Consolidated safety limits for RPM payload and CPIO archive processing.
    /// </summary>
    /// <param name="MaxEntryCount">Maximum entry count permitted in standard newc CPIO payloads (magic "070701" / "070702"), defaulting to 10,000.</param>
    /// <param name="MaxStrippedEntryCount">Maximum entry count permitted in RPM v6 indexed stripped CPIO payloads (magic "07070X"), defaulting to 50,000 to accommodate multi-subpackage distributions (such as glibc or linux-kernel).</param>
    /// <param name="MaxNameSize">Maximum byte length for CPIO file paths, defaulting to 4,096.</param>
    /// <param name="MaxSingleFileSize">Maximum allowable uncompressed size for any individual file, defaulting to 500 MB.</param>
    /// <param name="MaxTotalBytes">Maximum cumulative uncompressed bytes extracted across all archive entries, defaulting to 1 GB.</param>
    internal sealed record RpmPayloadLimits(
        int MaxEntryCount = 10_000,
        int MaxStrippedEntryCount = 50_000,
        int MaxNameSize = 4096,
        long MaxSingleFileSize = 500L * 1024 * 1024,
        long MaxTotalBytes = 1024L * 1024 * 1024); // 1 GB default

    internal static Task<Dictionary<string, ParsedSharedLibrary>> ExtractSharedLibrariesAsync(
        string rpmPath,
        CancellationToken ct = default)
        => ExtractSharedLibrariesAsync(rpmPath, limits: null, ct);

    internal static Task<Dictionary<string, ParsedSharedLibrary>> ExtractSharedLibrariesAsync(
        string rpmPath,
        long maxTotalBytes,
        CancellationToken ct = default)
        => ExtractSharedLibrariesAsync(
            rpmPath,
            new RpmPayloadLimits(MaxTotalBytes: maxTotalBytes > 0 ? maxTotalBytes : 1024L * 1024 * 1024),
            ct);

    internal static async Task<Dictionary<string, ParsedSharedLibrary>> ExtractSharedLibrariesAsync(
        string rpmPath,
        RpmPayloadLimits? limits,
        CancellationToken ct = default)
    {
        var effectiveLimits = limits ?? new RpmPayloadLimits();
        var result = new Dictionary<string, ParsedSharedLibrary>(StringComparer.Ordinal);

        await using var rpmFileStream = new FileStream(rpmPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);

        // Read Lead (96 bytes)
        var lead = new byte[96];
        var leadRead = await rpmFileStream.ReadAsync(lead.AsMemory(0, 96), ct);
        if (leadRead < 96)
            throw new InvalidDataException($"Invalid RPM file: truncated lead (read {leadRead} bytes).");

        if (lead[0] != 0xED || lead[1] != 0xAB || lead[2] != 0xEE || lead[3] != 0xDB)
            throw new InvalidDataException("Invalid RPM magic number in lead.");

        // Read Signature Header (skip)
        await SkipHeaderStructureAsync(rpmFileStream, alignTo8Bytes: true, ct);

        // Read Main Header (parse metadata tags: DIRINDEXES, BASENAMES, etc.)
        var metadata = await ReadMainHeaderMetadataAsync(rpmFileStream, ct);

        // Current stream position is now at the beginning of payload
        try
        {
            await using var decompressedStream = CreateDecompressionStream(rpmFileStream);

            // Probe CPIO magic (first 6 bytes)
            var initialMagic = new byte[6];
            var readMagic = await ReadExactAsync(decompressedStream, initialMagic, 6, ct);
            if (readMagic < 6)
                throw new InvalidDataException("CPIO payload archive is empty or truncated.");

            var magicStr = Encoding.ASCII.GetString(initialMagic);
            if (magicStr == "070701" || magicStr == "070702")
            {
                await ExtractNewcCpioLibrariesAsync(decompressedStream, initialMagic, result, effectiveLimits, ct);
            }
            else if (magicStr == "07070X")
            {
                if (metadata.Files.Count == 0)
                {
                    throw new InvalidDataException("Corrupted RPM payload: indexed stripped CPIO archive requires package header file metadata, but file table is empty.");
                }

                // Stripped CPIO archives index all filesystem paths from the RPM header table.
                // Large multi-subpackage distributions (such as glibc or linux-kernel) routinely
                // contain tens of thousands of indexed files, so the default limit is 50,000 unless overridden.
                await ExtractStrippedCpioLibrariesAsync(decompressedStream, initialMagic, metadata.Files, result, effectiveLimits, ct);
            }
            else
            {
                throw new InvalidDataException($"Unsupported or unrecognized CPIO payload header magic: '{magicStr}'.");
            }
        }
        catch (Exception ex) when (IsCorruptedOrTruncatedPayloadException(ex))
        {
            throw new InvalidDataException($"Corrupted or truncated RPM payload stream: {ex.Message}", ex);
        }

        return result;
    }

    private static bool IsCorruptedOrTruncatedPayloadException(Exception ex)
    {
        if (ex is SharpCompress.Common.ArchiveException
               or SharpCompress.Common.ArchiveOperationException
               or EndOfStreamException
               or ZstdSharp.ZstdException)
        {
            return true;
        }

        if (ex is InvalidDataException ide)
        {
            if (ide.Message.StartsWith("Corrupted or truncated RPM payload stream", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Safety limits and unsupported format diagnostics must propagate without corruption prefix
            if (ide.Message.Contains("safety limit", StringComparison.OrdinalIgnoreCase) ||
                ide.Message.Contains("out of bounds", StringComparison.OrdinalIgnoreCase) ||
                ide.Message.Contains("Unsupported or unrecognized", StringComparison.OrdinalIgnoreCase) ||
                ide.Message.Contains("not supported", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        return false;
    }

    private static async Task<RpmPackageMetadata> ReadMainHeaderMetadataAsync(Stream stream, CancellationToken ct)
    {
        var intro = new byte[16];
        var introRead = await ReadExactAsync(stream, intro, 16, ct);
        if (introRead < 16)
            throw new InvalidDataException("Truncated RPM main header intro structure.");

        if (intro[0] != 0x8E || intro[1] != 0xAD || intro[2] != 0xE8)
            throw new InvalidDataException("Invalid RPM main header magic.");

        var nindex = BinaryPrimitives.ReadInt32BigEndian(intro.AsSpan(8, 4));
        var hsize = BinaryPrimitives.ReadInt32BigEndian(intro.AsSpan(12, 4));

        if (nindex < 0 || hsize < 0 || nindex > 50_000 || hsize > 16_000_000)
            throw new InvalidDataException($"Corrupted RPM main header dimensions: index={nindex}, dataSize={hsize}");

        var indexBytes = new byte[nindex * 16];
        var indexRead = await ReadExactAsync(stream, indexBytes, indexBytes.Length, ct);
        if (indexRead < indexBytes.Length)
            throw new InvalidDataException("Truncated RPM main header index entries.");

        var dataBytes = new byte[hsize];
        var dataRead = await ReadExactAsync(stream, dataBytes, hsize, ct);
        if (dataRead < hsize)
            throw new InvalidDataException("Truncated RPM main header data section.");

        return RpmPackageMetadata.Parse(indexBytes, nindex, dataBytes);
    }

    /// <summary>
    /// Checks whether an RPM package contains at least one parseable 64-bit ELF shared library binary.
    /// Useful for quickly filtering out auxiliary packages (e.g. docs, headers, tools) from ABI diff pipelines.
    /// Throws InvalidDataException or NotSupportedException if the RPM package cannot be parsed.
    /// </summary>
    public static async Task<bool> ContainsSharedLibrariesAsync(string rpmPath, CancellationToken ct = default)
    {
        if (!File.Exists(rpmPath))
            return false;

        var libs = await ExtractSharedLibrariesAsync(rpmPath, ct);
        return libs.Count > 0;
    }

    private static async Task SkipHeaderStructureAsync(Stream stream, bool alignTo8Bytes, CancellationToken ct)
    {
        var intro = new byte[16];
        var introRead = await stream.ReadAsync(intro.AsMemory(0, 16), ct);
        if (introRead < 16)
            throw new InvalidDataException("Truncated RPM header intro structure.");

        if (intro[0] != 0x8E || intro[1] != 0xAD || intro[2] != 0xE8)
            throw new InvalidDataException("Invalid RPM header magic.");

        var nindex = BinaryPrimitives.ReadInt32BigEndian(intro.AsSpan(8, 4));
        var hsize = BinaryPrimitives.ReadInt32BigEndian(intro.AsSpan(12, 4));

        if (nindex < 0 || hsize < 0 || nindex > 50_000 || hsize > 16_000_000)
            throw new InvalidDataException($"Corrupted RPM header dimensions: index={nindex}, dataSize={hsize}");

        long bytesToSkip = (long)nindex * 16 + hsize;
        if (alignTo8Bytes)
        {
            var totalWithIntro = 16 + bytesToSkip;
            var pad = (8 - (totalWithIntro % 8)) % 8;
            bytesToSkip += pad;
        }

        if (stream.CanSeek)
        {
            stream.Seek(bytesToSkip, SeekOrigin.Current);
        }
        else
        {
            var buffer = new byte[8192];
            while (bytesToSkip > 0)
            {
                var toRead = (int)Math.Min(buffer.Length, bytesToSkip);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct);
                if (read <= 0) break;
                bytesToSkip -= read;
            }
        }
    }

    internal static Stream CreateDecompressionStream(Stream stream)
    {
        // Probe first 6 bytes to detect compression format
        var magic = new byte[6];
        var read = stream.Read(magic, 0, 6);
        if (read < 4)
            throw new InvalidDataException("Payload stream truncated before compression header.");

        if (!stream.CanSeek)
        {
            throw new NotSupportedException("Payload decompression requires a seekable stream.");
        }

        stream.Seek(-read, SeekOrigin.Current);

        // GZip: 1F 8B
        if (magic[0] == 0x1F && magic[1] == 0x8B)
        {
            return new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        }

        // ZStandard: 28 B5 2F FD
        if (magic[0] == 0x28 && magic[1] == 0xB5 && magic[2] == 0x2F && magic[3] == 0xFD)
        {
            return new ZstdSharp.DecompressionStream(stream, leaveOpen: true);
        }

        // Uncompressed cpio: magic "070701" or "070702" or "07070X"
        if (magic[0] == (byte)'0' && magic[1] == (byte)'7' && magic[2] == (byte)'0' && magic[3] == (byte)'7')
        {
            return stream;
        }

        // XZ: FD 37 7A 58 5A 00
        if (magic[0] == 0xFD && magic[1] == 0x37 && magic[2] == 0x7A && magic[3] == 0x58)
        {
            if (read < 6)
                throw new InvalidDataException("XZ payload header truncated.");
            if (magic[4] == 0x5A && magic[5] == 0x00)
                return new SharpCompress.Compressors.Xz.XZStream(stream);
        }

        // BZip2: 42 5A 68 ("BZh")
        if (magic[0] == 0x42 && magic[1] == 0x5A && magic[2] == 0x68)
        {
            return SharpCompress.Compressors.BZip2.BZip2Stream.Create(
                stream,
                SharpCompress.Compressors.CompressionMode.Decompress,
                decompressConcatenated: false,
                leaveOpen: true,
                tolerateTruncatedStream: false);
        }

        // LZMA: 5D ...
        if (magic[0] == 0x5D)
        {
            var props = new byte[5];
            var sizeBuf = new byte[8];
            try
            {
                stream.ReadExactly(props);
                stream.ReadExactly(sizeBuf);
            }
            catch (EndOfStreamException)
            {
                throw new InvalidDataException("LZMA payload header truncated.");
            }

            long uncompressedSize = BinaryPrimitives.ReadInt64LittleEndian(sizeBuf);
            return SharpCompress.Compressors.LZMA.LzmaStream.Create(props, stream, -1, uncompressedSize, leaveOpen: true);
        }

        throw new NotSupportedException(
            string.Format(CultureInfo.InvariantCulture, "Unsupported or unrecognized RPM payload compression format (magic: {0:X2} {1:X2} {2:X2} {3:X2}).",
                magic[0], magic[1], magic[2], magic[3]));
    }

    internal static Task ExtractNewcCpioLibrariesAsync(
        Stream cpioStream,
        byte[] initialMagic,
        Dictionary<string, ParsedSharedLibrary> result,
        long maxTotalBytes,
        CancellationToken ct)
        => ExtractNewcCpioLibrariesAsync(cpioStream, initialMagic, result, new RpmPayloadLimits(MaxTotalBytes: maxTotalBytes > 0 ? maxTotalBytes : 1024L * 1024 * 1024), ct);

    internal static async Task ExtractNewcCpioLibrariesAsync(
        Stream cpioStream,
        byte[] initialMagic,
        Dictionary<string, ParsedSharedLibrary> result,
        RpmPayloadLimits limits,
        CancellationToken ct)
    {
        var totalEntries = 0;
        long totalBytes = 0;
        var seenSoCount = 0;
        var parsedSoCount = 0;
        var sawTrailer = false;

        var headerBuf = new byte[110];
        var first = true;

        while (true)
        {
            if (first)
            {
                Array.Copy(initialMagic, 0, headerBuf, 0, 6);
                var rem = await ReadExactAsync(cpioStream, headerBuf.AsMemory(6, 104), ct);
                if (rem < 104)
                    break;
                first = false;
            }
            else
            {
                var read = await ReadExactAsync(cpioStream, headerBuf, 110, ct);
                if (read < 110)
                    break;
            }

            var magic = Encoding.ASCII.GetString(headerBuf, 0, 6);
            if (magic != "070701" && magic != "070702")
                break; // Not newc header or reached end/padding

            var modeHex = Encoding.ASCII.GetString(headerBuf, 14, 8);
            var fileSizeHex = Encoding.ASCII.GetString(headerBuf, 54, 8);
            var nameSizeHex = Encoding.ASCII.GetString(headerBuf, 94, 8);

            var mode = Convert.ToInt32(modeHex, 16);
            var fileSize = Convert.ToInt64(fileSizeHex, 16);
            var nameSize = Convert.ToInt32(nameSizeHex, 16);

            if (nameSize < 0 || nameSize > limits.MaxNameSize)
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture, "CPIO entry name size out of bounds: {0} bytes (max: {1}).", nameSize, limits.MaxNameSize));

            if (fileSize < 0 || fileSize > limits.MaxSingleFileSize)
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture, "CPIO file size out of bounds: {0} bytes (max: {1}).", fileSize, limits.MaxSingleFileSize));

            totalEntries++;
            if (totalEntries > limits.MaxEntryCount)
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture, "CPIO entry count exceeded safety limit of {0}.", limits.MaxEntryCount));

            totalBytes += fileSize;
            if (totalBytes > limits.MaxTotalBytes)
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture, "CPIO total payload uncompressed bytes exceeded safety limit of {0} bytes.", limits.MaxTotalBytes));

            var nameBuf = new byte[nameSize];
            var nameRead = await ReadExactAsync(cpioStream, nameBuf, nameSize, ct);
            if (nameRead < nameSize)
                throw new InvalidDataException("Truncated CPIO entry name.");

            // Read name padding to 4-byte boundary: (110 + nameSize) aligned to 4
            var namePad = (4 - ((110 + nameSize) % 4)) % 4;
            if (namePad > 0)
            {
                var padBuf = new byte[namePad];
                var padRead = await ReadExactAsync(cpioStream, padBuf, namePad, ct);
                if (padRead < namePad)
                    throw new InvalidDataException("Truncated CPIO name padding.");
            }

            var entryName = Encoding.ASCII.GetString(nameBuf).TrimEnd('\0');
            if (entryName == "TRAILER!!!")
            {
                sawTrailer = true;
                break;
            }

            var isRegularFile = (mode & 0xF000) == 0x8000;
            var isSharedLibName = entryName.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                                  entryName.Contains(".so.", StringComparison.OrdinalIgnoreCase);

            if (isRegularFile && isSharedLibName && fileSize > 0)
            {
                var elfBytes = new byte[fileSize];
                var elfRead = await ReadExactAsync(cpioStream, elfBytes, (int)fileSize, ct);
                if (elfRead < fileSize)
                    throw new InvalidDataException($"Truncated CPIO file payload for '{entryName}': expected {fileSize} bytes, read {elfRead}.");

                // Check for ELF magic header (0x7F, 'E', 'L', 'F').
                if (elfBytes.Length >= 4 &&
                    elfBytes[0] == 0x7F && elfBytes[1] == 0x45 && elfBytes[2] == 0x4C && elfBytes[3] == 0x46)
                {
                    seenSoCount++;
                    var parsed = ParseElf64(elfBytes, entryName);
                    if (parsed != null)
                    {
                        var libName = Path.GetFileName(entryName);
                        result[libName] = parsed;
                        parsedSoCount++;
                    }
                }
            }
            else
            {
                // Skip non-library files, directories, symlink destinations, or empty entries
                await SkipBytesAsync(cpioStream, fileSize, ct);
            }

            // Read data padding to 4-byte boundary
            var dataPad = (4 - ((int)(fileSize % 4))) % 4;
            if (dataPad > 0)
            {
                var padBuf = new byte[dataPad];
                var padRead = await ReadExactAsync(cpioStream, padBuf, dataPad, ct);
                if (padRead < dataPad)
                    throw new InvalidDataException("Truncated CPIO data padding.");
            }
        }

        if (totalEntries == 0)
        {
            throw new InvalidDataException("CPIO payload archive is empty or does not contain valid newc headers.");
        }

        if (!sawTrailer)
        {
            throw new InvalidDataException("CPIO archive truncated: missing TRAILER!!! entry.");
        }

        if (seenSoCount > 0 && parsedSoCount < seenSoCount)
        {
            throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture,
                "Found {0} shared library file(s) in RPM package, but only {1} could be parsed as valid 64-bit ELF binaries.",
                seenSoCount, parsedSoCount));
        }
    }

    internal static Task ExtractStrippedCpioLibrariesAsync(
        Stream cpioStream,
        byte[] initialMagic,
        IReadOnlyList<RpmFileEntry> files,
        Dictionary<string, ParsedSharedLibrary> result,
        long maxTotalBytes,
        CancellationToken ct)
        => ExtractStrippedCpioLibrariesAsync(cpioStream, initialMagic, files, result, new RpmPayloadLimits(MaxTotalBytes: maxTotalBytes > 0 ? maxTotalBytes : 1024L * 1024 * 1024), ct);

    internal static async Task ExtractStrippedCpioLibrariesAsync(
        Stream cpioStream,
        byte[] initialMagic,
        IReadOnlyList<RpmFileEntry> files,
        Dictionary<string, ParsedSharedLibrary> result,
        RpmPayloadLimits limits,
        CancellationToken ct)
    {
        var totalEntries = 0;
        long totalBytes = 0;
        var seenSoCount = 0;
        var parsedSoCount = 0;
        var sawTrailer = false;
        var digestToLib = new Dictionary<string, ParsedSharedLibrary>(StringComparer.Ordinal);

        var first = true;
        var headerBuf = new byte[16];

        while (true)
        {
            if (first)
            {
                Array.Copy(initialMagic, 0, headerBuf, 0, 6);
                var rem = await ReadExactAsync(cpioStream, headerBuf.AsMemory(6, 10), ct);
                if (rem < 10)
                    throw new InvalidDataException("Truncated stripped CPIO first entry header.");
                first = false;
            }
            else
            {
                var read = await ReadExactAsync(cpioStream, headerBuf, 16, ct);
                if (read == 0)
                    break;
                if (read < 16)
                {
                    var allZeros = true;
                    for (var z = 0; z < read; z++)
                    {
                        if (headerBuf[z] != 0) { allZeros = false; break; }
                    }
                    if (allZeros) break;
                    throw new InvalidDataException("Truncated stripped CPIO entry header.");
                }
            }

            if (headerBuf[0] == 0)
            {
                var nonZeroIdx = -1;
                for (var z = 0; z < 16; z++)
                {
                    if (headerBuf[z] != 0) { nonZeroIdx = z; break; }
                }

                if (nonZeroIdx < 0)
                {
                    continue;
                }
                else
                {
                    var shift = 16 - nonZeroIdx;
                    Array.Copy(headerBuf, nonZeroIdx, headerBuf, 0, shift);
                    var fillRead = await ReadExactAsync(cpioStream, headerBuf.AsMemory(shift, nonZeroIdx), ct);
                    if (fillRead < nonZeroIdx)
                        break;
                }
            }

            var magicStr = Encoding.ASCII.GetString(headerBuf, 0, 6);
            if (magicStr == "070701" || magicStr == "070702")
            {
                var restOfHeader = new byte[94];
                var restRead = await ReadExactAsync(cpioStream, restOfHeader, 94, ct);
                if (restRead == 94)
                {
                    var nameSizeHex = Encoding.ASCII.GetString(restOfHeader, 78, 8);
                    if (int.TryParse(nameSizeHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var nameSize) && nameSize > 0 && nameSize < 100)
                    {
                        var nameBytes = new byte[nameSize];
                        await ReadExactAsync(cpioStream, nameBytes, nameSize, ct);
                        var entryName = Encoding.ASCII.GetString(nameBytes).TrimEnd('\0');
                        if (entryName == "TRAILER!!!")
                        {
                            sawTrailer = true;
                            break;
                        }
                    }
                }
                break;
            }

            if (magicStr != "07070X")
            {
                break;
            }

            var fileIdxHex = Encoding.ASCII.GetString(headerBuf, 6, 8);
            if (!int.TryParse(fileIdxHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var fileIdx))
            {
                throw new InvalidDataException($"Invalid hex file index in stripped CPIO header: '{fileIdxHex}'");
            }

            if (fileIdx < 0 || fileIdx >= files.Count)
            {
                throw new InvalidDataException($"Stripped CPIO file index {fileIdx} exceeds package file table count {files.Count}.");
            }

            var entry = files[fileIdx];
            var fileSize = entry.Size;

            if (fileSize < 0 || fileSize > limits.MaxSingleFileSize)
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture, "File size out of bounds: {0} bytes (max: {1}).", fileSize, limits.MaxSingleFileSize));

            totalEntries++;
            if (totalEntries > limits.MaxStrippedEntryCount)
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture, "Entry count exceeded safety limit of {0}.", limits.MaxStrippedEntryCount));

            totalBytes += fileSize;
            if (totalBytes > limits.MaxTotalBytes)
                throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture, "Total payload uncompressed bytes exceeded safety limit of {0} bytes.", limits.MaxTotalBytes));

            var isRegularFile = entry.Mode == 0 || (entry.Mode & 0xF000) == 0x8000;
            var isSharedLibName = entry.Path.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                                  entry.Path.Contains(".so.", StringComparison.OrdinalIgnoreCase);

            if (isRegularFile && isSharedLibName && fileSize > 0)
            {
                var elfBytes = new byte[fileSize];
                var readBytes = await ReadExactAsync(cpioStream, elfBytes, (int)fileSize, ct);
                if (readBytes < fileSize)
                    throw new InvalidDataException($"Truncated file payload for {entry.Path}: expected {fileSize} bytes, read {readBytes}.");

                if (elfBytes.Length >= 4 &&
                    elfBytes[0] == 0x7F && elfBytes[1] == 0x45 && elfBytes[2] == 0x4C && elfBytes[3] == 0x46)
                {
                    seenSoCount++;
                    var parsed = ParseElf64(elfBytes, entry.Path);
                    if (parsed != null)
                    {
                        var libName = Path.GetFileName(entry.Path);
                        result[libName] = parsed;
                        parsedSoCount++;

                        if (!string.IsNullOrEmpty(entry.Digest))
                        {
                            digestToLib[entry.Digest] = parsed;
                        }
                    }
                }
            }
            else
            {
                await SkipBytesAsync(cpioStream, fileSize, ct);
            }

            var dataPad = (4 - ((int)(fileSize % 4))) % 4;
            if (dataPad > 0)
            {
                var padBuf = new byte[dataPad];
                var padRead = await ReadExactAsync(cpioStream, padBuf, dataPad, ct);
                if (padRead < dataPad)
                    throw new InvalidDataException("Truncated stripped CPIO data padding.");
            }
        }

        if (!sawTrailer)
        {
            throw new InvalidDataException("Stripped CPIO archive truncated: missing TRAILER!!! entry.");
        }

        foreach (var file in files)
        {
            var isRegularFile = file.Mode == 0 || (file.Mode & 0xF000) == 0x8000;
            var isSharedLibName = file.Path.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                                  file.Path.Contains(".so.", StringComparison.OrdinalIgnoreCase);
            if (isRegularFile && isSharedLibName && !string.IsNullOrEmpty(file.Digest))
            {
                var libName = Path.GetFileName(file.Path);
                if (!result.ContainsKey(libName) && digestToLib.TryGetValue(file.Digest, out var existingLib))
                {
                    result[libName] = existingLib;
                }
            }
        }

        if (totalEntries == 0)
        {
            throw new InvalidDataException("CPIO payload archive is empty or does not contain valid entries.");
        }

        if (seenSoCount > 0 && parsedSoCount < seenSoCount)
        {
            throw new InvalidDataException(string.Format(CultureInfo.InvariantCulture,
                "Found {0} shared library file(s) in RPM package, but only {1} could be parsed as valid 64-bit ELF binaries.",
                seenSoCount, parsedSoCount));
        }
    }

    /// <summary>
    /// Parses a 64-bit little-endian ELF binary (ELFCLASS64, ELFDATA2LSB) from raw bytes and extracts its exported symbols and SONAME.
    /// Returns <c>null</c> if the input is not a recognized ELF file (e.g. non-ELF script, symlink target, or truncated buffer &lt; 6 bytes)
    /// or if ELF section headers are malformed.
    /// Throws <see cref="NotSupportedException"/> if the binary is identified as an unsupported architecture
    /// (such as 32-bit ELF or big-endian ELF) to guarantee fail-closed visibility and prevent silent omissions.
    /// Throws <see cref="InvalidDataException"/> if ELF class or data encoding fields contain unrecognized values.
    /// </summary>
    internal static ParsedSharedLibrary? ParseElf64(byte[] elf, string filename)
    {
        if (elf.Length < 6)
            return null;

        // Check magic: \x7fELF
        if (elf[0] != 0x7F || elf[1] != 0x45 || elf[2] != 0x4C || elf[3] != 0x46)
            return null;

        var elfClass = elf[4]; // 1 = 32-bit, 2 = 64-bit
        if (elfClass == 1)
        {
            throw new NotSupportedException(
                string.Format(CultureInfo.InvariantCulture,
                    "32-bit ELF binary '{0}' is not supported. Only 64-bit ELF (ELFCLASS64) binaries are supported.", filename));
        }

        if (elfClass != 2)
        {
            throw new InvalidDataException(
                string.Format(CultureInfo.InvariantCulture,
                    "Unrecognized ELF class '{0}' in '{1}'.", elfClass, filename));
        }

        var isLittleEndian = elf[5] == 1;
        if (elf[5] == 2)
        {
            throw new NotSupportedException(
                string.Format(CultureInfo.InvariantCulture,
                    "Big-endian ELF binary '{0}' is not supported. Only little-endian ELF binaries are supported.", filename));
        }

        if (!isLittleEndian)
        {
            throw new InvalidDataException(
                string.Format(CultureInfo.InvariantCulture,
                    "Unrecognized ELF data encoding '{0}' in '{1}'.", elf[5], filename));
        }

        if (elf.Length < 64)
            return null;

        var shoff = BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(40, 8));
        var shentsize = BinaryPrimitives.ReadInt16LittleEndian(elf.AsSpan(58, 2));
        var shnum = BinaryPrimitives.ReadInt16LittleEndian(elf.AsSpan(60, 2));

        if (shoff <= 0 || shnum <= 0 || shentsize < 64 || shoff + (shnum * shentsize) > elf.Length)
            return null;

        // Section header structures
        int? dynamicSecIdx = null;
        int? dynsymSecIdx = null;

        var sectionHeaders = new ElfSectionHeader[shnum];
        for (int i = 0; i < shnum; i++)
        {
            var offset = (int)(shoff + (i * shentsize));
            var sh = new ElfSectionHeader
            {
                NameOffset = BinaryPrimitives.ReadInt32LittleEndian(elf.AsSpan(offset, 4)),
                Type = BinaryPrimitives.ReadInt32LittleEndian(elf.AsSpan(offset + 4, 4)),
                Flags = BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(offset + 8, 8)),
                Addr = BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(offset + 16, 8)),
                Offset = BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(offset + 24, 8)),
                Size = BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(offset + 32, 8)),
                Link = BinaryPrimitives.ReadInt32LittleEndian(elf.AsSpan(offset + 40, 4)),
                Info = BinaryPrimitives.ReadInt32LittleEndian(elf.AsSpan(offset + 44, 4)),
                EntSize = BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(offset + 56, 8))
            };
            sectionHeaders[i] = sh;

            // SHT_DYNAMIC = 6
            if (sh.Type == 6)
                dynamicSecIdx = i;
            // SHT_DYNSYM = 11
            else if (sh.Type == 11)
                dynsymSecIdx = i;
        }

        string? soname = null;
        var exportedSymbols = new HashSet<string>(StringComparer.Ordinal);

        // Parse .dynamic for DT_SONAME (tag 14)
        if (dynamicSecIdx.HasValue)
        {
            var dynSh = sectionHeaders[dynamicSecIdx.Value];
            var strTabIdx = dynSh.Link;
            byte[]? dynStr = null;
            if (strTabIdx >= 0 && strTabIdx < shnum)
            {
                var strSh = sectionHeaders[strTabIdx];
                if (strSh.Offset + strSh.Size <= elf.Length)
                {
                    dynStr = new byte[strSh.Size];
                    Array.Copy(elf, (int)strSh.Offset, dynStr, 0, (int)strSh.Size);
                }
            }

            if (dynStr != null && dynSh.Offset + dynSh.Size <= elf.Length)
            {
                var entryCount = (int)(dynSh.Size / 16);
                for (int e = 0; e < entryCount; e++)
                {
                    var entryOffset = (int)(dynSh.Offset + (e * 16));
                    var tag = BinaryPrimitives.ReadInt64LittleEndian(elf.AsSpan(entryOffset, 8));
                    var val = BinaryPrimitives.ReadUInt64LittleEndian(elf.AsSpan(entryOffset + 8, 8));

                    if (tag == 0) // DT_NULL
                        break;

                    if (tag == 14) // DT_SONAME
                    {
                        soname = ReadNullTerminatedString(dynStr, (int)val);
                    }
                }
            }
        }

        // Parse .dynsym for exported symbols
        if (dynsymSecIdx.HasValue)
        {
            var symSh = sectionHeaders[dynsymSecIdx.Value];
            var strTabIdx = symSh.Link;
            byte[]? dynStr = null;
            if (strTabIdx >= 0 && strTabIdx < shnum)
            {
                var strSh = sectionHeaders[strTabIdx];
                if (strSh.Offset + strSh.Size <= elf.Length)
                {
                    dynStr = new byte[strSh.Size];
                    Array.Copy(elf, (int)strSh.Offset, dynStr, 0, (int)strSh.Size);
                }
            }

            if (dynStr != null && symSh.Offset + symSh.Size <= elf.Length)
            {
                var symEntSize = symSh.EntSize > 0 ? (int)symSh.EntSize : 24;
                var symCount = (int)(symSh.Size / symEntSize);

                for (int s = 0; s < symCount; s++)
                {
                    var sOffset = (int)(symSh.Offset + (s * symEntSize));
                    if (sOffset + 24 > elf.Length)
                        break;

                    var stName = BinaryPrimitives.ReadInt32LittleEndian(elf.AsSpan(sOffset, 4));
                    var stInfo = elf[sOffset + 4];
                    var stOther = elf[sOffset + 5];
                    var stShndx = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(sOffset + 6, 2));

                    var bind = (byte)(stInfo >> 4); // STB_GLOBAL = 1, STB_WEAK = 2
                    var visibility = (byte)(stOther & 0x03); // STV_DEFAULT = 0, STV_PROTECTED = 3

                    // Defined symbol in shared object (not SHN_UNDEF = 0)
                    if (stShndx != 0 && (bind == 1 || bind == 2) && (visibility == 0 || visibility == 3))
                    {
                        var symName = ReadNullTerminatedString(dynStr, stName);
                        if (!string.IsNullOrEmpty(symName))
                        {
                            exportedSymbols.Add(symName);
                        }
                    }
                }
            }
        }

        return new ParsedSharedLibrary(filename, soname, exportedSymbols);
    }

    private static string? ReadNullTerminatedString(byte[] buffer, int offset)
    {
        if (offset < 0 || offset >= buffer.Length)
            return null;

        var end = offset;
        while (end < buffer.Length && buffer[end] != 0)
        {
            end++;
        }

        return Encoding.UTF8.GetString(buffer, offset, end - offset);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, count - totalRead), ct);
            if (read <= 0)
                break;
            totalRead += read;
        }
        return totalRead;
    }

    private static async Task<int> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var totalRead = 0;
        var count = buffer.Length;
        while (totalRead < count)
        {
            var read = await stream.ReadAsync(buffer.Slice(totalRead, count - totalRead), ct);
            if (read <= 0)
                break;
            totalRead += read;
        }
        return totalRead;
    }

    private static async Task SkipBytesAsync(Stream stream, long count, CancellationToken ct)
    {
        if (stream.CanSeek)
        {
            stream.Seek(count, SeekOrigin.Current);
        }
        else
        {
            var buffer = new byte[8192];
            var remaining = count;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct);
                if (read <= 0)
                {
                    throw new InvalidDataException("Unexpected end of CPIO archive while skipping entry data.");
                }
                remaining -= read;
            }
        }
    }

    private class ElfSectionHeader
    {
        public int NameOffset { get; set; }
        public int Type { get; set; }
        public long Flags { get; set; }
        public long Addr { get; set; }
        public long Offset { get; set; }
        public long Size { get; set; }
        public int Link { get; set; }
        public int Info { get; set; }
        public long EntSize { get; set; }
    }
}

/// <summary>
/// Metadata model representing an inspected ELF shared library and its public ABI footprint.
/// </summary>
public record ParsedSharedLibrary(
    string FilePath,
    string? Soname,
    IReadOnlySet<string> ExportedSymbols);

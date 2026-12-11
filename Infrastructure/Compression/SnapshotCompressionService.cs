#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DotNetCqrsEventSourcing.Domain.Snapshots;
using DotNetCqrsEventSourcing.Shared.Results;

namespace DotNetCqrsEventSourcing.Infrastructure.Compression;

/// <summary>
/// Handles GZip compression and decompression of aggregate snapshot data,
/// reducing storage footprint for large serialized aggregate states.
/// </summary>
public interface ISnapshotCompressionService
{
    /// <summary>
    /// Compresses the snapshot's <c>AggregateData</c> in-place using GZip and
    /// updates the size metadata on the snapshot. No-ops if already compressed.
    /// </summary>
    Task<Result<AggregateSnapshot>> CompressAsync(
        AggregateSnapshot snapshot,
        CompressionLevel level = CompressionLevel.Optimal,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Decompresses the snapshot's <c>AggregateData</c> and returns the original
    /// JSON string. Returns the raw data unchanged if the snapshot is not compressed.
    /// Payloads written without the format marker are read as legacy GZip+Base64 data,
    /// and, if that fails, as plain JSON; anything else yields a failure result.
    /// </summary>
    Task<Result<string>> DecompressAsync(
        AggregateSnapshot snapshot,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns cumulative compression statistics across all snapshots processed
    /// by this service instance.
    /// </summary>
    SnapshotCompressionStats GetStats();
}

/// <summary>
/// GZip-backed implementation of <see cref="ISnapshotCompressionService"/>.
/// Thread-safe; statistics counters use Interlocked operations.
/// </summary>
public sealed class SnapshotCompressionService : ISnapshotCompressionService
{
    /// <summary>
    /// Marker prefixed to compressed payloads. It contains <c>:</c>, which is outside the
    /// Base64 alphabet, so marked payloads can never be mistaken for legacy unmarked ones.
    /// </summary>
    private const string CompressedPayloadPrefix = "GZIP1:";

    /// <summary>Size of the GZip trailer: CRC-32 followed by the uncompressed size, both little-endian.</summary>
    private const int GzipTrailerLength = 8;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly ILogger<SnapshotCompressionService> _logger;
    private long _totalOriginalBytes;
    private long _totalCompressedBytes;
    private int _snapshotsProcessed;

    /// <summary>Initialises the service with a required logger.</summary>
    public SnapshotCompressionService(ILogger<SnapshotCompressionService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<Result<AggregateSnapshot>> CompressAsync(
        AggregateSnapshot snapshot,
        CompressionLevel level = CompressionLevel.Optimal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.IsCompressed)
        {
            return Result<AggregateSnapshot>.Success(snapshot);
        }

        if (snapshot.AggregateData == null)
        {
            return Result<AggregateSnapshot>.Failure("EMPTY_DATA", "Snapshot contains no data to compress");
        }

        if (string.IsNullOrWhiteSpace(snapshot.AggregateData) && snapshot.AggregateData != "")
        {
            return Result<AggregateSnapshot>.Failure("EMPTY_DATA", "Snapshot contains only whitespace");
        }

        try
        {
            var originalBytes = Encoding.UTF8.GetBytes(snapshot.AggregateData);

            using var output = new MemoryStream();
            await using (var gzip = new GZipStream(output, level))
            {
                await gzip.WriteAsync(originalBytes, cancellationToken);
            }

            var compressed = output.ToArray();

            snapshot.UncompressedSize = originalBytes.Length;
            // Zero-byte output (empty input) stays empty, as before, so it is not marked.
            var encoded = Convert.ToBase64String(compressed);
            snapshot.AggregateData = encoded.Length == 0 ? encoded : CompressedPayloadPrefix + encoded;
            snapshot.MarkCompressed(compressed.Length);
            snapshot.ComputeChecksum();

            Interlocked.Add(ref _totalOriginalBytes, originalBytes.Length);
            Interlocked.Add(ref _totalCompressedBytes, compressed.Length);
            Interlocked.Increment(ref _snapshotsProcessed);

            _logger.LogDebug(
                "Compressed snapshot {AggregateId}@v{Version}: {Original}B -> {Compressed}B ({Ratio:F1}% reduction)",
                snapshot.AggregateId, snapshot.Version,
                originalBytes.Length, compressed.Length,
                snapshot.GetCompressionRatio());

            return Result<AggregateSnapshot>.Success(snapshot);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to compress snapshot {AggregateId}@v{Version}",
                snapshot.AggregateId, snapshot.Version);
            return Result<AggregateSnapshot>.Failure("COMPRESSION_FAILED", ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<Result<string>> DecompressAsync(
        AggregateSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (!snapshot.IsCompressed)
        {
            return Result<string>.Success(snapshot.AggregateData);
        }

        if (string.IsNullOrWhiteSpace(snapshot.AggregateData))
        {
            return Result<string>.Failure("EMPTY_DATA", "Snapshot contains no compressed data");
        }

        try
        {
            var decompressed = await InflateAsync(snapshot.AggregateData, cancellationToken);

            _logger.LogDebug(
                "Decompressed snapshot {AggregateId}@v{Version}: {Size}B",
                snapshot.AggregateId, snapshot.Version, decompressed.Length);

            return Result<string>.Success(decompressed);
        }
        catch (Exception) when (IsJsonObject(snapshot.AggregateData))
        {
            _logger.LogWarning(
                "Snapshot {AggregateId}@v{Version} is not GZip-encoded; reading it as a plain JSON payload",
                snapshot.AggregateId, snapshot.Version);

            return Result<string>.Success(snapshot.AggregateData);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to decompress snapshot {AggregateId}@v{Version}",
                snapshot.AggregateId, snapshot.Version);
            return Result<string>.Failure("DECOMPRESSION_FAILED", ex.Message);
        }
    }

    /// <summary>
    /// Inflates a stored payload. A payload carrying <see cref="CompressedPayloadPrefix"/> is
    /// decoded directly; an unmarked payload is treated as legacy Base64-encoded GZip data.
    /// </summary>
    /// <param name="payload">The stored snapshot data.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The decompressed UTF-8 text.</returns>
    /// <exception cref="FormatException">Thrown when the payload is not valid Base64.</exception>
    /// <exception cref="InvalidDataException">Thrown when the decoded bytes are not a valid GZip stream.</exception>
    private static async Task<string> InflateAsync(string payload, CancellationToken cancellationToken)
    {
        var encoded = payload.StartsWith(CompressedPayloadPrefix, StringComparison.Ordinal)
            ? payload[CompressedPayloadPrefix.Length..]
            : payload;

        var compressedBytes = Convert.FromBase64String(encoded);

        using var input = new MemoryStream(compressedBytes);
        using var output = new MemoryStream();
        await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
        {
            await gzip.CopyToAsync(output, cancellationToken);
        }

        var inflated = output.ToArray();
        VerifyGzipTrailer(compressedBytes, inflated);

        return Encoding.UTF8.GetString(inflated);
    }

    /// <summary>
    /// Checks the GZip trailer against the inflated bytes. <see cref="GZipStream"/> ends silently when its
    /// input is cut short, so a truncated payload would otherwise decode to partial data.
    /// </summary>
    /// <param name="compressed">The GZip bytes that were inflated.</param>
    /// <param name="inflated">The bytes produced by inflating <paramref name="compressed"/>.</param>
    /// <exception cref="InvalidDataException">Thrown when the trailer is missing or does not match the inflated bytes.</exception>
    private static void VerifyGzipTrailer(byte[] compressed, byte[] inflated)
    {
        if (compressed.Length < GzipTrailerLength)
        {
            throw new InvalidDataException("GZip stream is truncated: trailer is missing.");
        }

        var trailer = compressed.AsSpan(compressed.Length - GzipTrailerLength);
        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
        var expectedSize = BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]);

        if (expectedSize != (uint)inflated.Length || expectedCrc != ComputeCrc32(inflated))
        {
            throw new InvalidDataException("GZip trailer does not match the decompressed data.");
        }
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (var n = 0; n < table.Length; n++)
        {
            var c = (uint)n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    /// <summary>
    /// Computes the IEEE CRC-32 used by the GZip format.
    /// </summary>
    /// <param name="data">The bytes to checksum.</param>
    /// <returns>The CRC-32 of <paramref name="data"/>.</returns>
    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    /// <summary>
    /// Determines whether the text is a syntactically valid JSON object.
    /// </summary>
    /// <param name="text">The text to inspect.</param>
    /// <returns><see langword="true"/> when the text parses as a JSON object; otherwise <see langword="false"/>.</returns>
    private static bool IsJsonObject(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public SnapshotCompressionStats GetStats() => new()
    {
        SnapshotsProcessed = _snapshotsProcessed,
        TotalOriginalBytes = _totalOriginalBytes,
        TotalCompressedBytes = _totalCompressedBytes,
        OverallCompressionRatio = _totalOriginalBytes > 0
            ? 100.0 * (1.0 - (double)_totalCompressedBytes / _totalOriginalBytes)
            : 0.0
    };
}

/// <summary>
/// Cumulative compression statistics emitted by <see cref="SnapshotCompressionService"/>.
/// </summary>
public sealed class SnapshotCompressionStats
{
    /// <summary>Total number of snapshots that have been compressed.</summary>
    public int SnapshotsProcessed { get; init; }

    /// <summary>Sum of all original (uncompressed) byte sizes.</summary>
    public long TotalOriginalBytes { get; init; }

    /// <summary>Sum of all resulting compressed byte sizes.</summary>
    public long TotalCompressedBytes { get; init; }

    /// <summary>Overall storage saving expressed as a percentage (0–100).</summary>
    public double OverallCompressionRatio { get; init; }

    /// <inheritdoc />
    public override string ToString()
        => $"SnapshotCompressionStats {{ Processed={SnapshotsProcessed}, " +
           $"Original={TotalOriginalBytes}B, Compressed={TotalCompressedBytes}B, " +
           $"Ratio={OverallCompressionRatio:F1}% }}";
}

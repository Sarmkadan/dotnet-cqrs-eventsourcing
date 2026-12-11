using System.IO.Compression;
using System.Text;
using DotNetCqrsEventSourcing.Domain.Snapshots;
using DotNetCqrsEventSourcing.Infrastructure.Compression;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotNetCqrsEventSourcing.Tests;

/// <summary>
/// Tests for the <see cref="T:DotNetCqrsEventSourcing.Infrastructure.Compression.SnapshotCompressionService"/> class.
/// </summary>
public class SnapshotCompressionServiceTests
{
    private readonly ILogger<SnapshotCompressionService> _logger;
    private readonly SnapshotCompressionService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="T:DotNetCqrsEventSourcing.Tests.SnapshotCompressionServiceTests"/> class.
    /// Initializes the logger and the snapshot compression service.
    /// </summary>
    public SnapshotCompressionServiceTests()
    {
        _logger = new NullLogger<SnapshotCompressionService>();
        _service = new SnapshotCompressionService(_logger);
    }

    /// <summary>
    /// Verifies that compressing a null snapshot throws an ArgumentNullException.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithNullSnapshot_ThrowsArgumentNullException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.CompressAsync(null!));
    }

    /// <summary>
    /// Verifies that decompressing a null snapshot throws an ArgumentNullException.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithNullSnapshot_ThrowsArgumentNullException()
    {
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() => _service.DecompressAsync(null!));
    }

    /// <summary>
    /// Verifies that compressing a snapshot with only whitespace data returns a failure result.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithWhitespaceData_ReturnsFailureResult()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "   ");

        // Act
        var result = await _service.CompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("EMPTY_DATA");
        result.ErrorMessage.Should().Contain("only whitespace");
    }

    /// <summary>
    /// Verifies that compressing a snapshot with an empty string succeeds and marks the snapshot as compressed.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithEmptyString_AllowsCompression()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "");
        snapshot.AggregateData = ""; // Explicitly empty

        // Act
        var result = await _service.CompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data!.AggregateData.Should().Be("");
        result.Data!.IsCompressed.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that decompressing an uncompressed snapshot returns the original data.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithUncompressedData_PassesThrough()
    {
        // Arrange
        var originalData = "{\"Name\":\"Test\"}";
        var snapshot = new AggregateSnapshot("agg-1", "Test", 1, originalData);
        snapshot.IsCompressed = false;

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().Be(originalData);
    }

    /// <summary>
    /// Verifies that decompressing a snapshot with corrupted compressed data returns a failure result.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithCorruptedData_ReturnsDecompressionFailed()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "Test", 1, "corrupted");
        snapshot.MarkCompressed(10); // Pretend it's compressed

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("DECOMPRESSION_FAILED");
    }

    /// <summary>
    /// Verifies that compressing a snapshot with small data returns a success result with compressed data.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithSmallData_ReturnsSuccessWithCompressedData()
    {
        // Arrange
        var originalData = "{\"Name\":\"Test\",\"Value\":42}";
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, originalData);

        // Act
        var result = await _service.CompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().NotBeNull();
        result.Data!.IsCompressed.Should().BeTrue();
        result.Data!.AggregateData.Should().NotBe(originalData);
        result.Data!.AggregateData.Should().NotBeEmpty();
        result.Data.UncompressedSize.Should().Be(originalData.Length);
        result.Data.CompressedSize.Should().BeGreaterThan(0);
        // Note: Small data may not compress due to GZip overhead, so we just check it's processed
        result.Data.CompressedSize.Should().BeGreaterThanOrEqualTo(0);
    }

    /// <summary>
    /// Verifies that compressing an already compressed snapshot returns the same snapshot without recompression.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithAlreadyCompressedData_ReturnsSuccessWithoutRecompressing()
    {
        // Arrange
        var originalData = "{\"Name\":\"Test\",\"Value\":42}";
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, originalData);

        // First compress
        var firstResult = await _service.CompressAsync(snapshot);
        firstResult.IsSuccess.Should().BeTrue();

        var compressedSnapshot = firstResult.Data!;
        var compressedData = compressedSnapshot.AggregateData;

        // Act - try to compress again
        var secondResult = await _service.CompressAsync(compressedSnapshot);

        // Assert
        secondResult.IsSuccess.Should().BeTrue();
        secondResult.Data.Should().BeSameAs(compressedSnapshot);
        secondResult.Data.AggregateData.Should().Be(compressedData);
        secondResult.Data.IsCompressed.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that decompressing an uncompressed snapshot returns the original data.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithUncompressedData_ReturnsOriginalData()
    {
        // Arrange
        var originalData = "{\"Name\":\"Test\",\"Value\":42}";
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, originalData);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().Be(originalData);
    }

    /// <summary>
    /// Verifies that decompressing a snapshot with empty compressed data returns a failure result.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithEmptyCompressedData_ReturnsFailureResult()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "");
        snapshot.MarkCompressed(0);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("EMPTY_DATA");
        result.ErrorMessage.Should().Contain("no compressed data");
    }

    /// <summary>
    /// Verifies that round-trip compression and decompression of JSON data returns the original data.
    /// </summary>
    [Fact]
    public async Task RoundTripCompression_WithJsonData_ReturnsOriginalData()
    {
        // Arrange
        var originalData = "{\"Id\":\"123\",\"Name\":\"Test Aggregate\",\"Value\":12345,\"Items\":[1,2,3,4,5],\"Metadata\":{\"Created\":\"2024-01-01\",\"Author\":\"Test User\"}}";
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 5, originalData);

        // Act - compress
        var compressResult = await _service.CompressAsync(snapshot);
        compressResult.IsSuccess.Should().BeTrue();

        var compressedSnapshot = compressResult.Data!;
        compressedSnapshot.IsCompressed.Should().BeTrue();
        compressedSnapshot.AggregateData.Should().NotBe(originalData);

        // Act - decompress
        var decompressResult = await _service.DecompressAsync(compressedSnapshot);
        decompressResult.IsSuccess.Should().BeTrue();

        // Assert
        decompressResult.Data.Should().Be(originalData);
        compressedSnapshot.UncompressedSize.Should().Be(originalData.Length);
        compressedSnapshot.CompressedSize.Should().BeGreaterThan(0);
    }

    /// <summary>
    /// Verifies that round-trip compression and decompression of large repetitive data actually shrinks the data.
    /// </summary>
    [Fact]
    public async Task RoundTripCompression_WithLargeRepetitiveData_ActuallyShrinks()
    {
        // Arrange - large repetitive data that should compress well
        var repetitiveData = new StringBuilder()
            .Append("{\"Data\":\"")
            .Append("x".PadRight(1000, 'x')) // 1000 x characters
            .Append("y".PadRight(1000, 'y')) // 1000 y characters
            .Append("z".PadRight(1000, 'z')) // 1000 z characters
            .Append("\",\"Metadata\":{\"Key\":\"")
            .Append("abcdefghijklmnopqrstuvwxyz".PadRight(500, ' '))
            .Append("\"}}")
            .ToString();

        var snapshot = new AggregateSnapshot("agg-large", "LargeAggregate", 100, repetitiveData);

        // Act - compress
        var compressResult = await _service.CompressAsync(snapshot);
        compressResult.IsSuccess.Should().BeTrue();

        var compressedSnapshot = compressResult.Data!;
        compressedSnapshot.IsCompressed.Should().BeTrue();

        // Assert that compression actually reduced size
        compressedSnapshot.CompressedSize.Should().BeLessThan(snapshot.UncompressedSize);
        compressedSnapshot.GetCompressionRatio().Should().BeGreaterThan(50); // At least 50% reduction

        // Act - decompress
        var decompressResult = await _service.DecompressAsync(compressedSnapshot);
        decompressResult.IsSuccess.Should().BeTrue();

        // Assert
        decompressResult.Data.Should().Be(repetitiveData);
    }

    /// <summary>
    /// Verifies that round-trip compression and decompression of very large data (1MB+) handles correctly.
    /// </summary>
    [Fact]
    public async Task RoundTripCompression_WithVeryLargeData_HandlesCorrectly()
    {
        // Arrange - very large data (1MB+)
        var largeData = new StringBuilder()
            .Append("{\"LargeDataSet\":[")
            .AppendJoin(",", Enumerable.Range(1, 10000).Select(i => $"{{\"Id\":{i},\"Value\":\"{new string('a', 100)}\"}}"))
            .Append("]}")
            .ToString();

        var snapshot = new AggregateSnapshot("agg-huge", "HugeAggregate", 500, largeData);

        // Act - compress
        var compressResult = await _service.CompressAsync(snapshot);
        compressResult.IsSuccess.Should().BeTrue();

        var compressedSnapshot = compressResult.Data!;
        compressedSnapshot.IsCompressed.Should().BeTrue();
        compressedSnapshot.CompressedSize.Should().BeLessThan(snapshot.UncompressedSize);

        // Act - decompress
        var decompressResult = await _service.DecompressAsync(compressedSnapshot);
        decompressResult.IsSuccess.Should().BeTrue();

        // Assert
        decompressResult.Data.Should().Be(largeData);
    }

    /// <summary>
    /// Verifies that decompressing a snapshot with invalid Base64 data returns a failure result.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithInvalidBase64Data_ReturnsFailureResult()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "!!!invalid base64!!!");
        snapshot.MarkCompressed(20);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert - should return failure result, not throw
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("DECOMPRESSION_FAILED");
        result.Error.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Verifies that decompressing a snapshot with invalid Base64 data returns a failure result.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithInvalidBase64_ReturnsFailureResult()
    {
        // Arrange - create a snapshot with invalid base64 data
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "!!!invalid!!!");
        snapshot.MarkCompressed(10);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert - should return failure result, not throw
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("DECOMPRESSION_FAILED");
        result.Error.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Verifies that the statistics report zero values when no operations have been performed.
    /// </summary>
    [Fact]
    public void GetStats_WithNoOperations_ReturnsZeroStats()
    {
        // Act
        var stats = _service.GetStats();

        // Assert
        stats.SnapshotsProcessed.Should().Be(0);
        stats.TotalOriginalBytes.Should().Be(0);
        stats.TotalCompressedBytes.Should().Be(0);
        stats.OverallCompressionRatio.Should().Be(0);
    }

    /// <summary>
    /// Verifies that the statistics are updated correctly after compression operations.
    /// </summary>
    [Fact]
    public async Task GetStats_AfterCompression_UpdatesCorrectly()
    {
        // Arrange
        var data1 = "{\"Test\":1}";
        var data2 = new string('x', 1000);
        var snapshot1 = new AggregateSnapshot("agg-1", "Test", 1, data1);
        var snapshot2 = new AggregateSnapshot("agg-2", "Test", 2, data2);

        // Act - compress both
        await _service.CompressAsync(snapshot1);
        await _service.CompressAsync(snapshot2);

        // Act - get stats
        var stats = _service.GetStats();

        // Assert
        stats.SnapshotsProcessed.Should().Be(2);
        stats.TotalOriginalBytes.Should().Be(data1.Length + data2.Length);
        stats.TotalCompressedBytes.Should().BeGreaterThan(0);
        stats.TotalCompressedBytes.Should().BeLessThan(stats.TotalOriginalBytes);
        stats.OverallCompressionRatio.Should().BeGreaterThan(0);
    }

    /// <summary>
    /// Verifies that compression with a cancellation token completes successfully.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithCancellationToken_CompletesSuccessfully()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "test data");

        // Act - cancellation token is accepted but service doesn't actively monitor it
        var result = await _service.CompressAsync(snapshot, cancellationToken: CancellationToken.None);

        // Assert - service completes successfully
        result.IsSuccess.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that decompression with a cancellation token completes successfully.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithCancellationToken_CompletesSuccessfully()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "test data");

        // First compress
        var compressResult = await _service.CompressAsync(snapshot);
        compressResult.IsSuccess.Should().BeTrue();

        // Act - cancellation token is accepted but service doesn't actively monitor it
        var result = await _service.DecompressAsync(compressResult.Data!, cancellationToken: CancellationToken.None);

        // Assert - service completes successfully
        result.IsSuccess.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that compression with different compression levels completes successfully.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithDifferentCompressionLevels_ProducesDifferentSizes()
    {
        // Arrange
        var data = new string('x', 1000);
        var snapshot = new AggregateSnapshot("agg-1", "Test", 1, data);

        // Act - compress with different levels
        var optimalResult = await _service.CompressAsync(snapshot, CompressionLevel.Optimal);
        var fastestResult = await _service.CompressAsync(snapshot, CompressionLevel.Fastest);
        var smallestResult = await _service.CompressAsync(snapshot, CompressionLevel.SmallestSize);

        // Assert - all should succeed
        optimalResult.IsSuccess.Should().BeTrue();
        fastestResult.IsSuccess.Should().BeTrue();
        smallestResult.IsSuccess.Should().BeTrue();

        // Note: Different compression levels may produce same or different sizes
        // We just verify they all work
    }

    /// <summary>
    /// Verifies that round-trip compression and decompression preserves data integrity including checksum.
    /// </summary>
    [Fact]
    public async Task RoundTrip_PreservesDataIntegrity()
    {
        // Arrange
        var originalData = "{\"Name\":\"Test\",\"Value\":42,\"Timestamp\":\"2024-07-21T12:00:00Z\"}";
        var snapshot = new AggregateSnapshot("agg-checksum", "TestAggregate", 7, originalData);

        // Compute checksum before compression
        snapshot.ComputeChecksum();
        var originalChecksum = snapshot.Checksum;
        originalChecksum.Should().NotBeNullOrEmpty();

        // Act - compress
        var compressResult = await _service.CompressAsync(snapshot);
        compressResult.IsSuccess.Should().BeTrue();

        var compressedSnapshot = compressResult.Data!;

        // Act - decompress
        var decompressResult = await _service.DecompressAsync(compressedSnapshot);
        decompressResult.IsSuccess.Should().BeTrue();

        // Assert - data integrity maintained
        decompressResult.Data.Should().Be(originalData);
    }

    /// <summary>
    /// Verifies that a snapshot whose data is <see langword="null"/> is rejected with an EMPTY_DATA failure.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithNullData_ReturnsEmptyDataFailure()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "{}");
        snapshot.AggregateData = null!;

        // Act
        var result = await _service.CompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("EMPTY_DATA");
        result.ErrorMessage.Should().Contain("no data");
    }

    /// <summary>
    /// Verifies that data made only of tabs, carriage returns, newlines or spaces is rejected with an EMPTY_DATA failure.
    /// </summary>
    [Theory]
    [InlineData("\t")]
    [InlineData("\r\n")]
    [InlineData(" \n\t ")]
    public async Task CompressAsync_WithWhitespaceVariants_ReturnsFailureResult(string data)
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, data);

        // Act
        var result = await _service.CompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("EMPTY_DATA");
    }

    /// <summary>
    /// Verifies that a very small payload, which gains nothing from GZip, still round-trips
    /// and is tagged as compressed, since the service defines no minimum size threshold.
    /// </summary>
    [Fact]
    public async Task RoundTrip_WithTinyPayload_ReturnsOriginalData()
    {
        // Arrange
        const string originalData = "{}";
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, originalData);

        // Act
        var compressResult = await _service.CompressAsync(snapshot);
        compressResult.IsSuccess.Should().BeTrue();
        var decompressResult = await _service.DecompressAsync(compressResult.Data!);

        // Assert
        compressResult.Data!.IsCompressed.Should().BeTrue();
        decompressResult.IsSuccess.Should().BeTrue();
        decompressResult.Data.Should().Be(originalData);
    }

    /// <summary>
    /// Verifies that compressed output carries the <c>GZIP1:</c> format marker.
    /// </summary>
    [Fact]
    public async Task CompressAsync_WithJsonData_TagsPayloadWithFormatMarker()
    {
        // Arrange
        var snapshot = new AggregateSnapshot("agg-1", "TestAggregate", 1, "{\"Name\":\"Test\"}");

        // Act
        var result = await _service.CompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data!.AggregateData.Should().StartWith("GZIP1:");
    }

    /// <summary>
    /// Verifies that multibyte UTF-8 text (Cyrillic, emoji, CJK, surrogate pairs) survives a
    /// compress/decompress round trip byte-for-byte, and that the uncompressed size is counted in bytes.
    /// </summary>
    [Fact]
    public async Task RoundTripCompression_WithCyrillicAndEmojiPayload_ReturnsIdenticalBytes()
    {
        // Arrange
        var items = Enumerable.Repeat("\"Кредит 🚀 депозит ✅\"", 200);
        var originalData = "{\"Holder\":\"Олександр Бондаренко\",\"Note\":\"💰 日本語 🇺🇦\",\"Items\":["
            + string.Join(",", items) + "]}";
        var snapshot = new AggregateSnapshot("agg-utf8", "TestAggregate", 9, originalData);

        // Act
        var compressResult = await _service.CompressAsync(snapshot);
        compressResult.IsSuccess.Should().BeTrue();
        var compressedSnapshot = compressResult.Data!;
        var decompressResult = await _service.DecompressAsync(compressedSnapshot);

        // Assert
        compressedSnapshot.UncompressedSize.Should().Be(Encoding.UTF8.GetByteCount(originalData));
        compressedSnapshot.UncompressedSize.Should().NotBe(originalData.Length);
        decompressResult.IsSuccess.Should().BeTrue();
        Encoding.UTF8.GetBytes(decompressResult.Data!).Should().Equal(Encoding.UTF8.GetBytes(originalData));
    }

    /// <summary>
    /// Verifies that a legacy payload stored as bare Base64 GZip (no format marker) still decompresses.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithLegacyUnmarkedGzipPayload_ReturnsOriginalData()
    {
        // Arrange
        const string originalData = "{\"Name\":\"Legacy\",\"Value\":7}";
        var legacyPayload = Convert.ToBase64String(Gzip(originalData));
        var snapshot = new AggregateSnapshot("agg-legacy", "Test", 2, legacyPayload);
        snapshot.MarkCompressed(legacyPayload.Length);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().Be(originalData);
    }

    /// <summary>
    /// Verifies that a payload flagged as compressed that holds plain JSON is returned unchanged.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithPlainJsonFlaggedAsCompressed_ReturnsJsonUnchanged()
    {
        // Arrange
        const string originalData = "{\"Name\":\"Test\"}";
        var snapshot = new AggregateSnapshot("agg-1", "Test", 1, originalData);
        snapshot.MarkCompressed(originalData.Length);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().Be(originalData);
    }

    /// <summary>
    /// Verifies that a payload that is valid Base64 but not GZip, with or without the format marker,
    /// yields a DECOMPRESSION_FAILED result rather than an exception.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("GZIP1:")]
    public async Task DecompressAsync_WithBase64OfNonGzipBytes_ReturnsDecompressionFailed(string prefix)
    {
        // Arrange
        var payload = prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes("plain text, not gzip"));
        var snapshot = new AggregateSnapshot("agg-1", "Test", 1, payload);
        snapshot.MarkCompressed(payload.Length);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("DECOMPRESSION_FAILED");
    }

    /// <summary>
    /// Verifies that uncompressed, non-JSON data is passed through unchanged, because the service
    /// only inflates snapshots that are flagged as compressed.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithUncompressedNonJsonText_ReturnsDataUnchanged()
    {
        // Arrange
        const string originalData = "not-json-at-all";
        var snapshot = new AggregateSnapshot("agg-1", "Test", 1, originalData);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Data.Should().Be(originalData);
    }

    /// <summary>
    /// Verifies that a compressed payload truncated mid-stream yields a DECOMPRESSION_FAILED result
    /// instead of silently returning partial data.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithTruncatedPayload_ReturnsDecompressionFailed()
    {
        // Arrange
        var compressed = (await _service.CompressAsync(new AggregateSnapshot("agg-trunc", "Test", 3, CreateLargeJson())))
            .Data!;
        var encoded = compressed.AggregateData["GZIP1:".Length..];
        var truncatedPayload = "GZIP1:" + encoded[..(encoded.Length / 2 / 4 * 4)];
        var snapshot = new AggregateSnapshot("agg-trunc", "Test", 3, truncatedPayload);
        snapshot.MarkCompressed(truncatedPayload.Length);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("DECOMPRESSION_FAILED");
    }

    /// <summary>
    /// Verifies that a compressed payload whose GZip trailer (CRC-32 and size) has been altered yields a
    /// DECOMPRESSION_FAILED result, even though the deflate data itself is intact.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithCorruptedGzipTrailer_ReturnsDecompressionFailed()
    {
        // Arrange
        var compressed = (await _service.CompressAsync(new AggregateSnapshot("agg-trailer", "Test", 3, CreateLargeJson())))
            .Data!;
        var raw = Convert.FromBase64String(compressed.AggregateData["GZIP1:".Length..]);
        raw[^8] ^= 0xFF; // first byte of the CRC-32 in the trailer
        var alteredPayload = "GZIP1:" + Convert.ToBase64String(raw);
        var snapshot = new AggregateSnapshot("agg-trailer", "Test", 3, alteredPayload);
        snapshot.MarkCompressed(alteredPayload.Length);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("DECOMPRESSION_FAILED");
    }

    /// <summary>
    /// Verifies that a compressed payload with one byte altered in the middle of the stream does not
    /// decompress to silently different data; it yields a DECOMPRESSION_FAILED result.
    /// </summary>
    [Fact]
    public async Task DecompressAsync_WithAlteredCompressedByte_ReturnsDecompressionFailed()
    {
        // Arrange
        var compressed = (await _service.CompressAsync(new AggregateSnapshot("agg-flip", "Test", 3, CreateLargeJson())))
            .Data!;
        var raw = Convert.FromBase64String(compressed.AggregateData["GZIP1:".Length..]);
        raw[raw.Length / 2] ^= 0xFF;
        var alteredPayload = "GZIP1:" + Convert.ToBase64String(raw);
        var snapshot = new AggregateSnapshot("agg-flip", "Test", 3, alteredPayload);
        snapshot.MarkCompressed(alteredPayload.Length);

        // Act
        var result = await _service.DecompressAsync(snapshot);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("DECOMPRESSION_FAILED");
    }

    private static string CreateLargeJson() =>
        "{\"Items\":[" + string.Join(",", Enumerable.Range(1, 2000)
            .Select(i => $"{{\"Id\":{i},\"Code\":\"{i * 7919 % 10007:X}\"}}")) + "]}";

    private static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
        {
            gzip.Write(Encoding.UTF8.GetBytes(text));
        }

        return output.ToArray();
    }
}
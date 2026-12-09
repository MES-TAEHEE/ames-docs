using AMES.Pda.Services;
using Xunit;

namespace AMES.Api.Tests;

public sealed class PhomemoM220PrinterTests
{
    [Fact]
    public async Task Batch_writes_distinct_labels_in_order_to_one_stream()
    {
        using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource();
        var sent = 0;

        await PhomemoM220Printer.WriteLabelsAsync(output, [[0xA5], [0x5A]], () => sent++, timeout);

        Assert.Equal(2, sent);
        var bytes = output.ToArray();
        Assert.Equal(56, bytes.Length);
        Assert.Equal(0xA5, bytes[19]);
        Assert.Equal(0x5A, bytes[47]);
    }

    [Fact]
    public async Task Batch_stops_at_a_failed_label_without_marking_it_sent()
    {
        using var output = new FailOnSecondFlushStream();
        using var timeout = new CancellationTokenSource();
        var sent = 0;

        await Assert.ThrowsAsync<IOException>(() =>
            PhomemoM220Printer.WriteLabelsAsync(output, [[0xA5], [0x5A], [0xFF]], () => sent++, timeout));

        Assert.Equal(1, sent);
        Assert.Equal(56, output.Length);
    }

    [Fact]
    public async Task Stop_between_labels_keeps_the_completed_label_and_sends_no_more_bytes()
    {
        using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource();
        var sent = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PhomemoM220Printer.WriteLabelsAsync(output, [[0xA5], [0x5A]], () =>
            {
                sent++;
                timeout.Cancel();
            }, timeout));

        Assert.Equal(1, sent);
        Assert.Equal(28, output.Length);
    }

    [Fact]
    public async Task Stop_during_a_label_does_not_mark_it_sent()
    {
        using var timeout = new CancellationTokenSource();
        using var output = new CancelOnThirdWriteStream(timeout);
        var sent = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PhomemoM220Printer.WriteLabelsAsync(output, [new byte[256]], () => sent++, timeout));

        Assert.Equal(0, sent);
        Assert.Equal(19 + 128, output.Length);
    }

    private sealed class CancelOnThirdWriteStream(CancellationTokenSource cancellation) : MemoryStream
    {
        private int _writes;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            if (++_writes == 3) cancellation.Cancel();
        }
    }

    private sealed class FailOnSecondFlushStream : MemoryStream
    {
        private int _flushes;

        public override Task FlushAsync(CancellationToken cancellationToken)
            => ++_flushes == 2 ? Task.FromException(new IOException("Connection closed.")) : base.FlushAsync(cancellationToken);
    }
}

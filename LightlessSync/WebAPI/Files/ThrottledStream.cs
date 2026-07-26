namespace LightlessSync.WebAPI.Files
{
    /// <summary>
    ///     Class for streaming data with throttling support.
    ///     Borrowed from https://github.com/bezzad/Downloader
    /// </summary>
    internal class ThrottledStream : Stream
    {
        public static long Infinite => long.MaxValue;
        private readonly Stream _baseStream;
        private readonly Bandwidth _bandwidth = new();
        private readonly Lock _bandwidthChangeLock = new();
        private long _bandwidthLimit;
        private CancellationTokenSource _bandwidthChangeTokenSource = new();
        private int _wasBandwidthLimited;
        private bool _disposed;

        /// <summary>
        ///     Initializes a new instance of the <see cref="T:ThrottledStream" /> class.
        /// </summary>
        /// <param name="baseStream">The base stream.</param>
        /// <param name="bandwidthLimit">The maximum bytes per second that can be transferred through the base stream.</param>
        /// <exception cref="ArgumentNullException">Thrown when <see cref="baseStream" /> is a null reference.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when <see cref="BandwidthLimit" /> is a negative value.</exception>
        public ThrottledStream(Stream baseStream, long bandwidthLimit)
        {
            if (bandwidthLimit < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bandwidthLimit),
                    bandwidthLimit, "The maximum number of bytes per second can't be negative.");
            }

            _baseStream = baseStream ?? throw new ArgumentNullException(nameof(baseStream));
            BandwidthLimit = bandwidthLimit;
        }

        /// <summary>
        ///     Bandwidth Limit (in B/s)
        /// </summary>
        /// <value>The maximum bytes per second.</value>
        public long BandwidthLimit
        {
            get => Volatile.Read(ref _bandwidthLimit);
            set
            {
                var normalizedLimit = value <= 0 ? Infinite : value;
                CancellationTokenSource previousTokenSource;
                lock (_bandwidthChangeLock)
                {
                    if (_disposed || _bandwidthLimit == normalizedLimit)
                    {
                        return;
                    }

                    _bandwidthLimit = normalizedLimit;
                    _bandwidth.BandwidthLimit = normalizedLimit;
                    previousTokenSource = _bandwidthChangeTokenSource;
                    _bandwidthChangeTokenSource = new();
                }

                previousTokenSource.Cancel();
                previousTokenSource.Dispose();
            }
        }

        public bool WasBandwidthLimited => Volatile.Read(ref _wasBandwidthLimited) != 0;

        /// <inheritdoc />
        public override bool CanRead => _baseStream.CanRead;

        /// <inheritdoc />
        public override bool CanSeek => _baseStream.CanSeek;

        /// <inheritdoc />
        public override bool CanWrite => _baseStream.CanWrite;

        /// <inheritdoc />
        public override long Length => _baseStream.Length;

        /// <inheritdoc />
        public override long Position
        {
            get => _baseStream.Position;
            set => _baseStream.Position = value;
        }

        /// <inheritdoc />
        public override void Flush()
        {
            _baseStream.Flush();
        }

        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin)
        {
            return _baseStream.Seek(offset, origin);
        }

        /// <inheritdoc />
        public override void SetLength(long value)
        {
            _baseStream.SetLength(value);
        }

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (BandwidthLimit == Infinite)
                return _baseStream.Read(buffer, offset, count);

            var read = _baseStream.Read(buffer, offset, GetLimitedReadSize(count));
            Throttle(read).Wait();
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (BandwidthLimit == Infinite)
                return _baseStream.ReadAsync(buffer, offset, count, cancellationToken);

            return ReadThrottledAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (BandwidthLimit == Infinite)
                return _baseStream.ReadAsync(buffer, cancellationToken);

            return ReadThrottledAsync(buffer, cancellationToken);
        }

        private async Task<int> ReadThrottledAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _baseStream
                .ReadAsync(buffer, offset, GetLimitedReadSize(count), cancellationToken)
                .ConfigureAwait(false);
            await Throttle(read, cancellationToken).ConfigureAwait(false);
            return read;
        }

        private async ValueTask<int> ReadThrottledAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var read = await _baseStream
                .ReadAsync(buffer[..GetLimitedReadSize(buffer.Length)], cancellationToken)
                .ConfigureAwait(false);
            await Throttle(read, cancellationToken).ConfigureAwait(false);
            return read;
        }

        private int GetLimitedReadSize(int requested)
        {
            const int intervalsPerSecond = 20;
            var limit = BandwidthLimit;
            return limit == Infinite
                ? requested
                : (int)Math.Min(requested, Math.Max(1, limit / intervalsPerSecond));
        }

        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count)
        {
            Throttle(count).Wait();
            _baseStream.Write(buffer, offset, count);
        }

        /// <inheritdoc />
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Throttle(count, cancellationToken).ConfigureAwait(false);
            await _baseStream.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CancellationTokenSource? tokenSource = null;
                lock (_bandwidthChangeLock)
                {
                    if (!_disposed)
                    {
                        _disposed = true;
                        tokenSource = _bandwidthChangeTokenSource;
                    }
                }

                if (tokenSource != null)
                {
                    tokenSource.Cancel();
                    tokenSource.Dispose();
                    _baseStream.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        private async Task Throttle(int transmissionVolume, CancellationToken token = default)
        {
            if (transmissionVolume <= 0 || BandwidthLimit == Infinite)
                return;

            Volatile.Write(ref _wasBandwidthLimited, 1);
            _bandwidth.CalculateSpeed(transmissionVolume);
            await Sleep(_bandwidth.PopSpeedRetrieveTime(), token).ConfigureAwait(false);
        }

        private async Task Sleep(int time, CancellationToken token = default)
        {
            if (time <= 0)
            {
                return;
            }

            CancellationTokenSource linkedTokenSource;
            lock (_bandwidthChangeLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token, _bandwidthChangeTokenSource.Token);
            }

            using (linkedTokenSource)
            {
                try
                {
                    await Task.Delay(time, linkedTokenSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    // apply the new bandwidth limit immediately
                }
            }
        }

        /// <inheritdoc />
        public override string ToString()
        {
            return _baseStream?.ToString() ?? string.Empty;
        }

        private sealed class Bandwidth
        {
            private long _count;
            private int _lastSecondCheckpoint;
            private long _lastTransferredBytesCount;
            private int _speedRetrieveTime;
            public double Speed { get; private set; }
            public double AverageSpeed { get; private set; }
            private long _bandwidthLimit;
            public long BandwidthLimit
            {
                get => Volatile.Read(ref _bandwidthLimit);
                set => Volatile.Write(ref _bandwidthLimit, value);
            }

            public Bandwidth()
            {
                BandwidthLimit = long.MaxValue;
                Reset();
            }

            public void CalculateSpeed(long receivedBytesCount)
            {
                int elapsedTime = Environment.TickCount - _lastSecondCheckpoint + 1;
                receivedBytesCount = Interlocked.Add(ref _lastTransferredBytesCount, receivedBytesCount);
                double momentSpeed = receivedBytesCount * 1000 / (double)elapsedTime; // B/s

                if (1000 < elapsedTime)
                {
                    Speed = momentSpeed;
                    AverageSpeed = ((AverageSpeed * _count) + Speed) / (_count + 1);
                    _count++;
                    SecondCheckpoint();
                }

                if (momentSpeed >= BandwidthLimit)
                {
                    var expectedTime = receivedBytesCount * 1000 / BandwidthLimit;
                    Interlocked.Add(ref _speedRetrieveTime, (int)expectedTime - elapsedTime);
                }
            }

            public int PopSpeedRetrieveTime()
            {
                return Interlocked.Exchange(ref _speedRetrieveTime, 0);
            }

            public void Reset()
            {
                SecondCheckpoint();
                _count = 0;
                Speed = 0;
                AverageSpeed = 0;
            }

            private void SecondCheckpoint()
            {
                Interlocked.Exchange(ref _lastSecondCheckpoint, Environment.TickCount);
                Interlocked.Exchange(ref _lastTransferredBytesCount, 0);
            }
        }
    }
}

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// When a client sends its Hello (#1301). Plain BCL; the caller supplies the clock.
    ///
    /// <para>The first Hello goes out as soon as the caller reports it is ready (handlers latched,
    /// local player spawned), then one every <see cref="RetrySeconds"/> until a Policy answers, at
    /// most <see cref="MaxAttempts"/> in total. Retrying covers a host whose handlers were not
    /// latched yet when the first one arrived, because NGO drops a named message with no handler
    /// silently. A host that never answers (vanilla, an older BloodVFX, or BloodFX disabled) leaves
    /// the client on the default not-allowed policy.</para>
    /// </summary>
    internal sealed class BloodFXHelloSchedule
    {
        internal const float RetrySeconds = 2f;
        internal const int MaxAttempts = 15;

        private int _attempts;
        private double _nextAt;
        private bool _answered;
        private bool _exhaustionReported;

        internal int Attempts => _attempts;

        internal bool Answered => _answered;

        /// <summary>True when a Hello is due at <paramref name="now"/>.</summary>
        internal bool ShouldSend(double now)
        {
            return !_answered && _attempts < MaxAttempts && now >= _nextAt;
        }

        internal void OnSent(double now)
        {
            _attempts++;
            _nextAt = now + RetrySeconds;
        }

        /// <summary>A Policy arrived; no further Hello is sent this session.</summary>
        internal void OnAnswered()
        {
            _answered = true;
        }

        /// <summary>
        /// True exactly once, when the last attempt's retry window has passed with no answer.
        /// </summary>
        internal bool TryTakeExhausted(double now)
        {
            if (_answered || _exhaustionReported || _attempts < MaxAttempts || now < _nextAt)
                return false;

            _exhaustionReported = true;
            return true;
        }

        /// <summary>New session: start over.</summary>
        internal void Reset()
        {
            _attempts = 0;
            _nextAt = 0d;
            _answered = false;
            _exhaustionReported = false;
        }
    }
}

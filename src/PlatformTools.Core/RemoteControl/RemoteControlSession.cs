using System;
using System.Threading;

namespace PlatformTools.Core.RemoteControl;

public sealed class TokenBucketRateLimiter(int maxTokens, TimeSpan refillInterval)
{
    private readonly object _sync = new();
    private double _tokens = maxTokens;
    private DateTimeOffset _lastRefill = DateTimeOffset.UtcNow;

    public bool TryConsume(int count = 1)
    {
        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            var elapsed = now - _lastRefill;
            if (elapsed > TimeSpan.Zero)
            {
                var refill = elapsed.TotalMilliseconds / refillInterval.TotalMilliseconds * maxTokens;
                _tokens = Math.Min(maxTokens, _tokens + refill);
                _lastRefill = now;
            }
            if (_tokens < count) return false;
            _tokens -= count;
            return true;
        }
    }
}

public enum RemoteInputKind { MouseMove, MouseDown, MouseUp, MouseWheel, KeyDown, KeyUp, TextInput }

public sealed record RemoteInputEvent(
    RemoteInputKind Kind,
    double NormalizedX = 0,
    double NormalizedY = 0,
    int ButtonOrKeyCode = 0,
    int WheelDelta = 0,
    string? Text = null);

public sealed record RemoteScreenFrame(
    int Width,
    int Height,
    byte[] BgraPixels,
    DateTimeOffset CapturedAt);

/// <summary>
/// Enforces authentication gating, view-only vs control mode, instant revocation,
/// and separate rate limits for screen media frames and input events.
/// </summary>
public sealed class RemoteControlSession(string sessionId, string sessionFingerprint, RemoteSessionPermissions? permissions = null)
{
    private readonly TokenBucketRateLimiter _frameLimiter = new(Math.Max(1, (permissions ?? new()).TargetFps), TimeSpan.FromSeconds(1));
    private readonly TokenBucketRateLimiter _inputLimiter = new(120, TimeSpan.FromSeconds(1));
    private readonly object _sync = new();

    public string SessionId { get; } = sessionId;
    public string SessionFingerprint { get; } = sessionFingerprint;
    public RemoteSessionPermissions Permissions { get; private set; } = permissions ?? new();
    public bool IsAuthenticated { get; private set; }
    public bool IsRevoked { get; private set; }
    public ConnectionPathMode PathMode { get; private set; } = ConnectionPathMode.Failed;
    public RemoteControlMode Mode => Permissions.AllowControl ? RemoteControlMode.AllowControl : RemoteControlMode.ViewOnly;

    public void Authorize(ConnectionPathMode pathMode)
    {
        lock (_sync)
        {
            if (IsRevoked) throw new InvalidOperationException("Session has been revoked.");
            IsAuthenticated = true;
            PathMode = pathMode;
        }
    }

    public void SetMode(RemoteControlMode mode)
    {
        lock (_sync)
        {
            Permissions = Permissions with { AllowControl = mode == RemoteControlMode.AllowControl };
        }
    }

    public void Revoke()
    {
        lock (_sync)
        {
            IsRevoked = true;
            IsAuthenticated = false;
            PathMode = ConnectionPathMode.Failed;
        }
    }

    public bool TryAcceptFrame(RemoteScreenFrame frame)
    {
        lock (_sync)
        {
            if (!IsAuthenticated || IsRevoked) return false;
        }
        return frame.Width > 0 && frame.Height > 0 && _frameLimiter.TryConsume();
    }

    public bool TryAcceptInput(RemoteInputEvent input)
    {
        lock (_sync)
        {
            if (!IsAuthenticated || IsRevoked || Mode != RemoteControlMode.AllowControl) return false;
        }
        return _inputLimiter.TryConsume();
    }
}

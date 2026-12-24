using Stellar.Abstractions.Domain;

namespace Stellar.PhotoStudio.Posing;

/// <summary>What the Person group shows for one person (the framework target holds the real state; this is the panel's
/// copy so the controls redraw without reading the game).</summary>
internal sealed class PersonUiState
{
    private float _headX, _headY, _eyesX, _eyesY;

    public EmoteInfo? Action { get; set; }
    /// <summary>The MMD pose file this person wears (POSE panel "MMD files", Plugin.MmdPose.cs); null = none. When set,
    /// <see cref="Action"/> is null and <see cref="Playing"/> / <see cref="Moment"/> are the file's (an animated .vmd).</summary>
    public PoseFile? Mmd { get; set; }
    public bool Playing { get; set; }
    public float Moment { get; set; }
    /// <summary><see cref="Action"/> is what the person was already doing (read from the game), not a pose we set.</summary>
    public bool Detected { get; set; }
    /// <summary>The user has set this person's pose (picked, paused, scrubbed or restarted): from then on our own state
    /// wins and the running action is no longer followed, until the person is reset.</summary>
    public bool UserPosed { get; set; }
    /// <summary><see cref="Action"/> is one of the player's unlocked emotes (a user pick always is; a detected action may
    /// not be — then ↺ cannot replay it).</summary>
    public bool ActionUnlocked { get; set; } = true;
    /// <summary>The face set on this person — a player or an NPC one (fw 2.42 <c>IPosing.AllExpressions</c>); null = none.</summary>
    public ExpressionInfo? Expression { get; set; }
    public bool Hold { get; set; } = true;   // owner P3: an expression holds until changed
    public float Yaw { get; set; }
    public LookMode Head { get; private set; }
    public LookMode Eyes { get; private set; }
    public bool HeadLocked { get; private set; }
    public bool EyesLocked { get; private set; }

    public LookMode Mode(LookPart part) => part == LookPart.Head ? Head : Eyes;
    public bool Locked(LookPart part) => part == LookPart.Head ? HeadLocked : EyesLocked;
    public float AimX(LookPart part) => part == LookPart.Head ? _headX : _eyesX;
    public float AimY(LookPart part) => part == LookPart.Head ? _headY : _eyesY;

    public void SetMode(LookPart part, LookMode mode)
    {
        if (part == LookPart.Head) Head = mode;
        else Eyes = mode;
    }

    public void SetLocked(LookPart part, bool locked)
    {
        if (part == LookPart.Head) HeadLocked = locked;
        else EyesLocked = locked;
    }

    public void SetAim(LookPart part, float x, float y)
    {
        if (part == LookPart.Head) { _headX = x; _headY = y; }
        else { _eyesX = x; _eyesY = y; }
    }
}

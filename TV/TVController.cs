using Boxroom_TV.Videos;
using MelonLoader;
using ModsPanel;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SteamShelf.Media.Videos;
using UnityEngine;

namespace Boxroom_TV.TV;

public sealed class TVController : MonoBehaviour
{
    private static readonly List<TVController> All = new();
    private const string BaseMapProperty = "_BaseMap";
    private const string BaseColorProperty = "_BaseColor";
    private const string ColorProperty = "_Color";
    private const string MainTextureProperty = "_MainTex";
    private const string EmissionMapProperty = "_EmissionMap";
    private const string EmissionColorProperty = "_EmissionColor";
    private const string EmissionStrengthProperty = "_EmissionStrength";

    private Renderer targetRenderer;
    private int materialIndex;
    private Material screenMaterial;
    private Material artworkOverrideMaterial;
    private Texture idleTexture;
    private Vector2 idleTextureScale;
    private Vector2 idleTextureOffset;
    private readonly Dictionary<string, TextureMapping> idlePropertyMappings = new(StringComparer.Ordinal);
    private VlcPlayerBackend player;
    private Light glow;
    private RenderTexture glowSample;
    private Texture2D glowPixels;
    private List<string> videos = new();
    private int currentIndex;
    private float volume;
    private float brightness = 1f;
    private bool powered = true;
    private bool loop = true;
    private float saveTimer;
    private float glowTimer;
    private string stateKey;
    private string originalPath;
    private int loadGeneration;
    private bool showAdvancedRemote;
    private bool showUrlEntry;
    private bool temporaryPlayback;
    private TVController temporaryLeader;
    private TVPlaybackSnapshot externalSnapshot;
    private Texture externalTexture;
    private bool externalTextureFlipVertically;
    private bool externalTextureFlipHorizontally;
    private bool externalTextureHasHorizontalOverride;
    private bool externalTextureHorizontalScaleNegative;
    private bool externalTextureHasVerticalOverride;
    private bool externalTextureVerticalScaleNegative;
    private string externalOwner;
    private Func<bool> externalIsFocused;
    private Action externalFocus;
    private Action externalReturnToRoom;
    private Action externalHold;
    private float externalHoldSeconds = 1.25f;
    private int externalClaimGeneration;
    private int activeExternalClaim;
    private string networkUrl = string.Empty;
    private ModMenu remoteMenu;
    private bool setupComplete;
    private bool screenMaterialWasReplaced;

    private readonly struct TextureMapping
    {
        internal TextureMapping(Vector2 scale, Vector2 offset)
        {
            Scale = scale;
            Offset = offset;
        }

        internal Vector2 Scale { get; }
        internal Vector2 Offset { get; }
    }

    internal bool HasLoadedSource => videos.Count > 0 || IsExternallyClaimed;
    internal bool IsExternallyClaimed => activeExternalClaim != 0;
    internal bool ScreenMaterialWasReplaced => screenMaterialWasReplaced || IsArtworkOverrideMaterial();
    internal Bounds ClaimedScreenBounds
    {
        get
        {
            if (targetRenderer == null) return new Bounds(transform.position, Vector3.zero);
            Mesh mesh = targetRenderer is SkinnedMeshRenderer skinned
                ? skinned.sharedMesh
                : targetRenderer.GetComponent<MeshFilter>()?.sharedMesh;
            if (mesh == null || materialIndex < 0 || materialIndex >= mesh.subMeshCount)
                return targetRenderer.bounds;

            Bounds local = mesh.GetSubMesh(materialIndex).bounds;
            Vector3 min = local.min;
            Vector3 max = local.max;
            Bounds world = new(targetRenderer.transform.TransformPoint(min), Vector3.zero);
            for (int x = 0; x < 2; x++)
            for (int y = 0; y < 2; y++)
            for (int z = 0; z < 2; z++)
                world.Encapsulate(targetRenderer.transform.TransformPoint(new Vector3(
                    x == 0 ? min.x : max.x,
                    y == 0 ? min.y : max.y,
                    z == 0 ? min.z : max.z)));
            return world;
        }
    }
    internal Vector3 ClaimedScreenForward => targetRenderer != null
        ? targetRenderer.transform.forward
        : transform.forward;

    internal bool TryProjectClaimedScreenPointer(Ray worldRay, out Vector2 screenPosition)
    {
        screenPosition = default;
        if (targetRenderer == null) return false;

        Mesh mesh = targetRenderer is SkinnedMeshRenderer skinned
            ? skinned.sharedMesh
            : targetRenderer.GetComponent<MeshFilter>()?.sharedMesh;
        if (mesh == null || materialIndex < 0 || materialIndex >= mesh.subMeshCount) return false;

        Bounds screen = mesh.GetSubMesh(materialIndex).bounds;
        Transform screenTransform = targetRenderer.transform;
        Vector3 origin = screenTransform.InverseTransformPoint(worldRay.origin);
        Vector3 direction = screenTransform.InverseTransformDirection(worldRay.direction);
        if (Mathf.Abs(direction.z) < 0.00001f) return false;

        float distance = (screen.center.z - origin.z) / direction.z;
        if (distance < 0f) return false;
        Vector3 point = origin + direction * distance;
        if (screen.size.x <= 0.00001f || screen.size.y <= 0.00001f ||
            point.x < screen.min.x || point.x > screen.max.x ||
            point.y < screen.min.y || point.y > screen.max.y)
            return false;

        screenPosition = new Vector2(
            Mathf.InverseLerp(screen.min.x, screen.max.x, point.x),
            Mathf.InverseLerp(screen.min.y, screen.max.y, point.y));
        return true;
    }

    internal bool TryGetClaimedScreenWorldPosition(Vector2 screenPosition, out Vector3 worldPosition)
    {
        worldPosition = default;
        if (targetRenderer == null) return false;
        Mesh mesh = targetRenderer is SkinnedMeshRenderer skinned
            ? skinned.sharedMesh
            : targetRenderer.GetComponent<MeshFilter>()?.sharedMesh;
        if (mesh == null || materialIndex < 0 || materialIndex >= mesh.subMeshCount) return false;

        Bounds screen = mesh.GetSubMesh(materialIndex).bounds;
        Vector3 local = new(
            Mathf.Lerp(screen.min.x, screen.max.x, Mathf.Clamp01(screenPosition.x)),
            Mathf.Lerp(screen.min.y, screen.max.y, Mathf.Clamp01(screenPosition.y)),
            screen.center.z);
        worldPosition = targetRenderer.transform.TransformPoint(local);
        return true;
    }

    public static TVController For(GameImagePainter painter, SteamShelf.Placeables.PlacementTag tag)
    {
        if (!TVDisplay.TryGet(painter, tag, out TVDisplay display)) return null;
        TVController controller = painter.GetComponent<TVController>() ?? painter.gameObject.AddComponent<TVController>();
        controller.Setup(display);
        return controller;
    }

    internal static void RefreshAllSettings()
    {
        foreach (TVController television in All.ToArray()) television.ApplyGlow();
    }

    internal static List<TVController> DiscoverAll()
    {
        foreach (GameImagePainter painter in Resources.FindObjectsOfTypeAll<GameImagePainter>())
        {
            if (painter == null || !painter.gameObject.activeInHierarchy || !painter.gameObject.scene.IsValid()) continue;
            SteamShelf.Placeables.PlacementTag tag = painter.GetComponent<SteamShelf.Placeables.PlacementTag>();
            For(painter, tag);
        }
        return All.Where(controller => controller != null && controller.gameObject.activeInHierarchy).Distinct().ToList();
    }

    internal static bool TryReturnFocusedExternalClaim()
    {
        foreach (TVController controller in All.ToArray())
            if (controller != null && controller.IsExternalFocusActive && controller.TryReturnExternalClaim())
                return true;
        return false;
    }

    internal static bool TryHoldFocusedExternalClaim(float heldSeconds)
    {
        foreach (TVController controller in All.ToArray())
            if (controller != null && controller.IsExternalFocusActive && controller.TryHoldExternalClaim(heldSeconds))
                return true;
        return false;
    }

    internal TVPlaybackSnapshot CaptureSnapshot() => new()
    {
        Videos = new List<string>(videos),
        CurrentIndex = currentIndex,
        PlaybackTime = player?.isPrepared == true ? player.time : 0,
        Volume = volume,
        Brightness = brightness,
        Powered = powered,
        Loop = loop,
        WasPlaying = player?.isPlaying == true
    };

    internal bool TryBeginExternalClaim(string ownerId, string displayName, out int token)
    {
        token = 0;
        if (IsExternallyClaimed) return false;

        externalSnapshot = CaptureSnapshot();
        player?.Pause();
        RefreshLiveScreenMaterial();
        CaptureIdleTextureMappings();
        externalTexture = null;
        externalTextureFlipVertically = false;
        externalTextureFlipHorizontally = false;
        externalTextureHasHorizontalOverride = false;
        externalTextureHorizontalScaleNegative = false;
        externalTextureHasVerticalOverride = false;
        externalTextureVerticalScaleNegative = false;
        externalOwner = string.IsNullOrWhiteSpace(displayName) ? ownerId : displayName;
        token = activeExternalClaim = ++externalClaimGeneration;
        ApplyScreen();
        ApplyGlow();
        return true;
    }

    internal bool IsExternalClaimActive(int token) => token != 0 && token == activeExternalClaim;

    private bool IsExternalFocusActive
    {
        get
        {
            if (!IsExternallyClaimed || externalIsFocused == null) return false;
            try { return externalIsFocused(); }
            catch (Exception exception)
            {
                MelonLogger.Warning($"[Boxroom-TV] Focus-state callback for '{externalOwner}' failed: {exception.Message}");
                return false;
            }
        }
    }

    internal bool SetExternalFocusHandlers(int token, Func<bool> isFocused, Action focus,
        Action returnToRoom, Action hold, float holdSeconds)
    {
        if (!IsExternalClaimActive(token) || isFocused == null || focus == null || returnToRoom == null)
            return false;
        externalIsFocused = isFocused;
        externalFocus = focus;
        externalReturnToRoom = returnToRoom;
        externalHold = hold;
        externalHoldSeconds = Mathf.Max(0.5f, holdSeconds);
        return true;
    }

    internal bool TryFocusExternalClaim()
    {
        if (!IsExternallyClaimed || externalFocus == null || IsExternalFocusActive) return false;
        try { externalFocus(); return true; }
        catch (Exception exception)
        {
            MelonLogger.Warning($"[Boxroom-TV] Could not focus '{externalOwner}': {exception.Message}");
            return false;
        }
    }

    private bool TryReturnExternalClaim()
    {
        if (externalReturnToRoom == null) return false;
        try { externalReturnToRoom(); return true; }
        catch (Exception exception)
        {
            MelonLogger.Warning($"[Boxroom-TV] Could not return from '{externalOwner}': {exception.Message}");
            return false;
        }
    }

    private bool TryHoldExternalClaim(float heldSeconds)
    {
        if (externalHold == null || heldSeconds < externalHoldSeconds) return false;
        try { externalHold(); return true; }
        catch (Exception exception)
        {
            MelonLogger.Warning($"[Boxroom-TV] Hold action for '{externalOwner}' failed: {exception.Message}");
            return false;
        }
    }

    internal bool SetExternalTexture(int token, Texture texture, bool flipVertically = false)
    {
        if (!IsExternalClaimActive(token)) return false;
        externalTexture = texture;
        externalTextureFlipVertically = flipVertically;
        externalTextureFlipHorizontally = false;
        externalTextureHasHorizontalOverride = false;
        externalTextureHorizontalScaleNegative = false;
        externalTextureHasVerticalOverride = flipVertically;
        externalTextureVerticalScaleNegative = flipVertically;
        ApplyScreen();
        ApplyGlow();
        return true;
    }

    internal bool SetExternalTextureOrientation(int token, Texture texture,
        bool horizontalScaleNegative, bool verticalScaleNegative)
    {
        if (!IsExternalClaimActive(token)) return false;
        externalTexture = texture;
        externalTextureFlipVertically = false;
        externalTextureFlipHorizontally = false;
        externalTextureHasHorizontalOverride = true;
        externalTextureHorizontalScaleNegative = horizontalScaleNegative;
        externalTextureHasVerticalOverride = true;
        externalTextureVerticalScaleNegative = verticalScaleNegative;
        ApplyScreen();
        ApplyGlow();
        return true;
    }

    internal void ReleaseExternalClaim(int token)
    {
        if (!IsExternalClaimActive(token)) return;
        TVPlaybackSnapshot snapshot = externalSnapshot;
        activeExternalClaim = 0;
        externalSnapshot = null;
        externalTexture = null;
        externalTextureFlipVertically = false;
        externalTextureFlipHorizontally = false;
        externalTextureHasHorizontalOverride = false;
        externalTextureHorizontalScaleNegative = false;
        externalTextureHasVerticalOverride = false;
        externalTextureVerticalScaleNegative = false;
        externalOwner = null;
        externalIsFocused = null;
        externalFocus = null;
        externalReturnToRoom = null;
        externalHold = null;
        externalHoldSeconds = 1.25f;
        RestoreSnapshot(snapshot);
    }

    internal void PlayTemporarySource(string source, string title, bool audible)
    {
        EnsurePlayer();
        temporaryPlayback = true;
        temporaryLeader = null;
        videos = new List<string> { source };
        currentIndex = 0;
        originalPath = source;
        powered = true;
        loop = true;
        volume = audible ? Mathf.Clamp01(Core.DefaultVolume.Value) : 0f;
        player.isLooping = true;
        LoadCurrent();
    }

    internal void FollowTemporarySource(TVController leader, string source)
    {
        temporaryPlayback = true;
        temporaryLeader = leader;
        loadGeneration++;
        player?.Stop();
        videos = new List<string> { source };
        currentIndex = 0;
        originalPath = source;
        powered = true;
        loop = false;
        volume = 0f;
        ApplyScreen();
        ApplyGlow();
    }

    internal void RestoreSnapshot(TVPlaybackSnapshot snapshot)
    {
        if (snapshot == null) return;
        temporaryPlayback = false;
        temporaryLeader = null;
        player?.ResetDecoder();
        videos = new List<string>(snapshot.Videos ?? new List<string>());
        currentIndex = videos.Count == 0 ? 0 : Mathf.Clamp(snapshot.CurrentIndex, 0, videos.Count - 1);
        volume = snapshot.Volume;
        brightness = snapshot.Brightness;
        powered = snapshot.Powered;
        loop = snapshot.Loop;
        if (player != null) player.isLooping = loop;
        if (videos.Count > 0) LoadCurrent(snapshot.PlaybackTime);
        else
        {
            player?.Stop();
            originalPath = null;
            ApplyScreen();
            ApplyGlow();
        }
        if ((!powered || !snapshot.WasPlaying) && player != null) player.prepareCompleted += prepared => prepared.Pause();
        SaveState();
    }

    private void Setup(TVDisplay display)
    {
        if (setupComplete) return;
        setupComplete = true;
        targetRenderer = display.Renderer;
        materialIndex = display.MaterialIndex;
        artworkOverrideMaterial = display.ArtworkOverrideMaterial;
        Material[] materials = targetRenderer.materials;
        if (display.OverrideMaterial != null) materials[materialIndex] = new Material(display.OverrideMaterial);
        else materials[materialIndex] = new Material(materials[materialIndex]);
        targetRenderer.materials = materials;
        screenMaterial = targetRenderer.materials[materialIndex];
        idleTexture = screenMaterial.mainTexture;
        CaptureIdleTextureMappings();
        stateKey = TVStateStore.CreateKey(transform, tagId: GetComponent<SteamShelf.Placeables.PlacementTag>()?.PlaceableData?.ID);
        volume = Mathf.Clamp01(Core.DefaultVolume.Value);

        var glowObject = new GameObject("Boxroom-TV Glow");
        glowObject.transform.SetParent(transform, false);
        glowObject.transform.position = targetRenderer.bounds.center;
        glow = glowObject.AddComponent<Light>();
        glow.type = LightType.Point;
        glow.range = 3f;
        glow.shadows = LightShadows.None;

        All.Add(this);
        RestoreState();
        ApplyGlow();
    }

    private VlcPlayerBackend EnsurePlayer()
    {
        if (player != null) return player;
        player = gameObject.AddComponent<VlcPlayerBackend>();
        player.playOnAwake = false;
        player.isLooping = loop;
        player.errorReceived += OnPlayerError;
        player.loopPointReached += OnPlaybackReachedEnd;
        player.prepareCompleted += prepared => { if (powered) prepared.Play(); };
        return player;
    }

    public void Play(VideoData movie)
    {
        if (IsExternallyClaimed)
        {
            ModsUi.ShowToast($"This TV is currently in use by {externalOwner}.");
            return;
        }
        if (BoxroomTvApi.IsSynchronizedPlaybackActive)
            BoxroomTvApi.StopSynchronizedPlayback();
        if (movie == null || movie.VideoPaths.Count == 0) return;
        List<string> requested = movie.VideoPaths.Where(File.Exists).ToList();
        if (videos.SequenceEqual(requested) && player != null && player.isPrepared)
        {
            ShowRemote();
            return;
        }
        videos = requested;
        if (videos.Count == 0) { ModsUi.ShowToast($"No playable files found for {movie.DisplayName}."); return; }
        currentIndex = 0;
        powered = true;
        LoadCurrent();
        ModsUi.ShowToast($"Playing {movie.DisplayName}");
    }

    public void ShowRemote()
    {
        if (IsExternallyClaimed)
        {
            ModsUi.ShowToast($"This TV is currently in use by {externalOwner}.");
            return;
        }
        if (BoxroomTvApi.IsSynchronizedPlaybackActive)
            BoxroomTvApi.StopSynchronizedPlayback();
        string title = videos.Count == 0 ? "No video loaded" : DisplayTitle(videos[currentIndex]);
        var menu = ModsUi.CreateMenu(Core.OwnerId + ".remote", "Boxroom-TV Remote", title);
        remoteMenu = menu;
        menu.Eyebrow = "TV REMOTE";
        float duration = Mathf.Max(1f, (float)(player?.length ?? 0));
        menu.AddSlider("Timeline", () => (float)(player?.time ?? 0),
                SetPlaybackTime, 0f, duration, true,
                seconds => $"{Format(seconds)} / {Format(duration)}")
            .AddButton(player != null && player.isPlaying ? "Pause" : "Play", TogglePlayPause);
        if (videos.Count > 1)
            menu.AddButton("Previous episode", PreviousFromRemote).AddButton("Next episode", NextFromRemote);

        menu.AddSlider("Volume", () => volume, value => { volume = value; SaveState(); },
                0f, 1f, false, value => $"{Mathf.RoundToInt(value * 100)}%")
            .AddDropdown("Audio language", () => player?.AudioTrackOptions ?? new[] { "Default" },
                () => player?.SelectedAudioTrackIndex ?? 0, index => player?.SelectAudioTrack(index))
            .AddDropdown("Subtitles", () => player?.SubtitleTrackOptions ?? new[] { "Off" },
                () => player?.SelectedSubtitleTrackIndex ?? 0, index => player?.SelectSubtitleTrack(index))
            .AddButton(showUrlEntry ? "Hide online player" : "Play an online video", () => { showUrlEntry = !showUrlEntry; ShowRemote(); });

        if (showUrlEntry)
            menu.AddTextInput("Video, YouTube, or Twitch URL", () => networkUrl, value => networkUrl = value,
                    "https://www.youtube.com/... or https://www.twitch.tv/...")
                .AddButton("Play online video", PlayNetworkUrl, "Resolve supported pages, then open with VLC");

        menu.AddButton(showAdvancedRemote ? "Hide advanced controls" : "Advanced controls",
            () => { showAdvancedRemote = !showAdvancedRemote; ShowRemote(); });
        if (showAdvancedRemote)
            menu.AddHeading("Advanced")
                .AddSlider("Picture brightness", () => brightness,
                    value => { brightness = value; ApplyScreen(); SaveState(); },
                    0f, 3f, false, value => value.ToString("0.0"))
                .AddSlider("Playback speed", () => player?.rate ?? 1f,
                    value => { if (player != null) player.rate = value; },
                    0.5f, 2f, false, value => value.ToString("0.00") + "x")
                .AddToggle("Loop current video", () => loop,
                    value => { loop = value; if (player != null) player.isLooping = value; SaveState(); })
                .AddButton(powered ? "Power off" : "Power on", TogglePower)
                .AddButton("Stop and clear", Stop);
        menu.Show();
    }

    private void PlayNetworkUrl()
    {
        string requested = (networkUrl ?? string.Empty).Trim();
        if (!Uri.TryCreate(requested, UriKind.Absolute, out Uri uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ModsUi.ShowToast("Enter a valid HTTP or HTTPS video URL.");
            return;
        }
        ModsUi.CloseMenu();
        StartCoroutine(ResolveAndPlayNetworkUrl(requested, 0));
    }

    private IEnumerator ResolveAndPlayNetworkUrl(string requested, double startTime)
    {
        string playbackUrl = requested;
        string audioUrl = null;
        bool isYouTube = IsYouTubeUrl(requested);
        bool isTwitch = IsTwitchUrl(requested);
        if (isYouTube || isTwitch)
        {
            string resolverName = Application.platform == RuntimePlatform.LinuxPlayer ? "yt-dlp" : "yt-dlp.exe";
            string resolver = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "UserData", "Boxroom-TV", "Tools", resolverName));
            if (!File.Exists(resolver))
            {
                ModsUi.ShowToast("The YouTube resolver is not installed.", 7f);
                yield break;
            }
            string service = isTwitch ? "Twitch" : "YouTube";
            ModsUi.ShowToast("Resolving " + service + " video...");
            string format = isYouTube
                ? "bestvideo[height<=720][ext=mp4]+bestaudio[ext=m4a]/bestvideo[height<=720]+bestaudio"
                : "best[height<=720]/best";
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = resolver,
                Arguments = "--no-playlist --no-warnings --get-url -f \"" + format + "\" -- \"" + requested.Replace("\"", "\\\"") + "\"",
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            System.Diagnostics.Process process;
            try { process = System.Diagnostics.Process.Start(start); }
            catch (Exception exception)
            {
                MelonLogger.Error("[Boxroom-TV] Could not start yt-dlp: " + exception);
                ModsUi.ShowToast("Could not start the YouTube resolver. See Latest.log.", 7f);
                yield break;
            }
            float deadline = Time.realtimeSinceStartup + 45f;
            while (!process.HasExited && Time.realtimeSinceStartup < deadline) yield return null;
            if (!process.HasExited)
            {
                try { process.Kill(); } catch { }
                process.Dispose();
                ModsUi.ShowToast(service + " resolution timed out.", 7f);
                yield break;
            }
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            int exitCode = process.ExitCode;
            process.Dispose();
            string[] resolvedUrls = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => Uri.TryCreate(line, UriKind.Absolute, out _)).ToArray();
            playbackUrl = resolvedUrls.FirstOrDefault();
            audioUrl = resolvedUrls.Skip(1).FirstOrDefault();
            bool missingAudio = isYouTube && !Uri.TryCreate(audioUrl, UriKind.Absolute, out _);
            if (exitCode != 0 || !Uri.TryCreate(playbackUrl, UriKind.Absolute, out _) || missingAudio)
            {
                MelonLogger.Error("[Boxroom-TV] yt-dlp failed: " + (string.IsNullOrWhiteSpace(error) ? "No playable URL returned." : error.Trim()));
                ModsUi.ShowToast(service + " could not be resolved. The stream may be offline or restricted.", 7f);
                yield break;
            }
        }
        videos = new List<string> { requested };
        currentIndex = 0;
        powered = true;
        originalPath = requested;
        int generation = ++loadGeneration;
        EnsurePlayer();
        player.audioSlaveUrl = audioUrl;
        ApplyScreen();
        BeginPreparedPlayback(playbackUrl, startTime, generation);
        SaveState();
        ModsUi.ShowToast(isTwitch ? "Playing Twitch stream" : isYouTube ? "Playing YouTube video" : "Opening URL with VLC...");
    }

    private static bool IsYouTubeUrl(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri uri)) return false;
        string host = uri.Host.ToLowerInvariant();
        return host == "youtu.be" || host == "youtube.com" || host.EndsWith(".youtube.com");
    }

    private static bool IsTwitchUrl(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri uri)) return false;
        string host = uri.Host.ToLowerInvariant();
        return host == "twitch.tv" || host.EndsWith(".twitch.tv");
    }

    private static bool NeedsWebResolver(string source) => IsYouTubeUrl(source) || IsTwitchUrl(source);

    private static string DisplayTitle(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out Uri uri) && !uri.IsFile)
            return string.IsNullOrWhiteSpace(uri.Host) ? "Network video" : uri.Host;
        return Path.GetFileNameWithoutExtension(source);
    }

    private void SetPlaybackTime(float seconds)
    {
        if (player?.isPrepared != true) return;
        player.time = Math.Max(0, Math.Min(player.length, seconds));
        SaveState();
    }

    private void CycleAudioTrack()
    {
        player?.CycleAudioTrack();
        ShowRemote();
    }

    private void CycleSubtitleTrack()
    {
        player?.CycleSubtitleTrack();
        ShowRemote();
    }

    private void LoadCurrent(double startTime = 0)
    {
        if (videos.Count == 0) return;
        EnsurePlayer();
        currentIndex = ((currentIndex % videos.Count) + videos.Count) % videos.Count;
        originalPath = videos[currentIndex];
        int generation = ++loadGeneration;
        ApplyScreen();
        BeginPreparedPlayback(originalPath, startTime, generation);
        SaveState();
    }

    private void BeginPreparedPlayback(string path, double startTime, int generation)
    {
        if (generation != loadGeneration || string.IsNullOrWhiteSpace(path)) return;
        player.url = path;
        Action<VlcPlayerBackend> seek = null;
        seek = prepared =>
        {
            prepared.prepareCompleted -= seek;
            if (startTime > 0 && startTime < prepared.length) prepared.time = startTime;
            if (remoteMenu?.IsOpen == true) ShowRemote();
        };
        player.prepareCompleted += seek;
        player.Prepare();
        ApplyScreen();
    }

    private void OnPlayerError(VlcPlayerBackend _, string error)
    {
        MelonLogger.Error("[Boxroom-TV] " + error);
        ModsUi.ShowToast(error + " See MelonLoader/Latest.log.", 7f);
    }

    private void OnPlaybackReachedEnd(VlcPlayerBackend _)
    {
        if (!loop && videos.Count > 1) Next();
    }

    private void TogglePlayPause()
    {
        if (player == null || videos.Count == 0) return;
        if (!powered) TogglePower();
        else if (player.isPlaying) player.Pause(); else player.Play();
        SaveState();
    }

    private void Previous() { if (videos.Count > 0) { currentIndex--; LoadCurrent(); } }
    private void Next() { if (videos.Count > 0) { currentIndex++; LoadCurrent(); } }
    private void PreviousFromRemote() { Previous(); ShowRemote(); }
    private void NextFromRemote() { Next(); ShowRemote(); }
    private void Seek(double seconds) { if (player?.isPrepared == true) player.time = Math.Max(0, Math.Min(player.length, player.time + seconds)); SaveState(); }
    private void ChangeVolume(float delta) { volume = Mathf.Clamp01(volume + delta); SaveState(); ShowRemote(); }
    private void ChangeBrightness(float delta) { brightness = Mathf.Clamp(brightness + delta, 0f, 3f); ApplyScreen(); SaveState(); ShowRemote(); }

    private void TogglePower()
    {
        powered = !powered;
        if (powered && videos.Count > 0) { EnsurePlayer().enabled = true; player.Play(); }
        else if (player != null) { player.Pause(); player.enabled = powered; }
        ApplyScreen();
        ApplyGlow();
        SaveState();
        ShowRemote();
    }

    private void Stop()
    {
        loadGeneration++;
        player?.Stop();
        videos.Clear();
        originalPath = null;
        currentIndex = 0;
        ApplyScreen();
        ApplyGlow();
        SaveState();
        ModsUi.CloseMenu();
    }

    private void Update()
    {
        RefreshLiveScreenMaterial();
        if (IsExternallyClaimed)
        {
            if (externalTexture != null && screenMaterial?.mainTexture != externalTexture)
                ApplyScreen();
        }
        else if (temporaryLeader != null)
        {
            Texture mirrored = ActivePlaybackTexture;
            if (powered && mirrored != null && screenMaterial?.mainTexture != mirrored)
                ApplyScreen();
        }
        else if (player != null)
        {
            player.SetSpatialAudio(targetRenderer != null ? targetRenderer.bounds.center : transform.position,
                volume, Core.AudioDistance.Value);

            // VLC creates its external Unity texture after playback has started.
            // Attach it as soon as the first frame becomes available instead of
            // leaving the material on the temporary idle texture.
            if (powered && videos.Count > 0 && player.texture != null && screenMaterial?.mainTexture != player.texture)
                ApplyScreen();
        }

        saveTimer += Time.deltaTime;
        if (!temporaryPlayback && !IsExternallyClaimed && videos.Count > 0 && saveTimer >= 5f) { saveTimer = 0; SaveState(); }
        if (!Core.AmbientGlow.Value || !powered || ActivePlaybackTexture == null) return;
        glowTimer += Time.deltaTime;
        if (glowTimer >= 0.12f) { glowTimer = 0; SampleGlow(); }
    }

    private void ApplyScreen()
    {
        RefreshLiveScreenMaterial();
        if (screenMaterial == null) return;
        if (IsExternallyClaimed)
        {
            ApplyScreenTexture(externalTexture != null ? externalTexture : Texture2D.blackTexture);
            ApplyExternalTextureMapping();
        }
        else if (!powered || videos.Count == 0)
        {
            ApplyScreenTexture(Texture2D.blackTexture);
            RestoreIdleTextureMapping();
        }
        else if (ActivePlaybackTexture != null)
        {
            ApplyScreenTexture(ActivePlaybackTexture);
            RestoreIdleTextureMapping();
        }
        else
        {
            ApplyScreenTexture(idleTexture);
            RestoreIdleTextureMapping();
        }
        ApplyScreenBrightness();
    }

    private void ApplyScreenTexture(Texture texture)
    {
        screenMaterial.mainTexture = texture;
        if (screenMaterial.HasProperty(BaseMapProperty)) screenMaterial.SetTexture(BaseMapProperty, texture);
        if (screenMaterial.HasProperty(MainTextureProperty)) screenMaterial.SetTexture(MainTextureProperty, texture);
        if (screenMaterial.HasProperty(EmissionMapProperty)) screenMaterial.SetTexture(EmissionMapProperty, texture);
    }

    private void ApplyScreenBrightness()
    {
        bool visible = IsExternallyClaimed
            ? externalTexture != null
            : powered && videos.Count > 0;
        // Treat the remote value as picture exposure rather than a linear light
        // multiplier. A cubic curve keeps 1.0 neutral while making 3.0 visibly
        // overexposed instead of merely increasing the room's reflected glow.
        float intensity = visible ? brightness * brightness * brightness : 0f;

        Color pictureColor = new(intensity, intensity, intensity, 1f);
        if (screenMaterial.HasProperty(BaseColorProperty))
            screenMaterial.SetColor(BaseColorProperty, pictureColor);
        if (screenMaterial.HasProperty(ColorProperty))
            screenMaterial.SetColor(ColorProperty, pictureColor);

        // BOXROOM's older Screen shader exposes a scalar emission control.
        if (screenMaterial.HasProperty(EmissionStrengthProperty))
            screenMaterial.SetFloat(EmissionStrengthProperty, intensity);

        // Native interactive TVs use URP/Lit. Their video must be bound as the
        // emission map and driven through _EmissionColor to avoid room lighting
        // making the screen nearly black.
        if (screenMaterial.HasProperty(EmissionColorProperty))
        {
            screenMaterial.EnableKeyword("_EMISSION");
            screenMaterial.SetColor(EmissionColorProperty, pictureColor);
        }
    }

    private void RestoreIdleTextureMapping()
    {
        ApplyNativeTextureMapping(null, null);
    }

    private void ApplyExternalTextureMapping()
    {
        bool? verticalScaleNegative = externalTextureHasVerticalOverride
            ? externalTextureVerticalScaleNegative
            : externalTextureFlipVertically ? true : null;
        bool? horizontalScaleNegative = externalTextureHasHorizontalOverride
            ? externalTextureHorizontalScaleNegative
            : externalTextureFlipHorizontally ? true : null;
        ApplyNativeTextureMapping(horizontalScaleNegative, verticalScaleNegative);
    }

    private void CaptureIdleTextureMappings()
    {
        if (screenMaterial == null) return;
        idleTextureScale = screenMaterial.mainTextureScale;
        idleTextureOffset = screenMaterial.mainTextureOffset;
        idlePropertyMappings.Clear();
        CaptureIdlePropertyMapping(BaseMapProperty);
        CaptureIdlePropertyMapping(MainTextureProperty);
        CaptureIdlePropertyMapping(EmissionMapProperty);
    }

    private void CaptureIdlePropertyMapping(string property)
    {
        if (!screenMaterial.HasProperty(property)) return;
        idlePropertyMappings[property] = new TextureMapping(
            screenMaterial.GetTextureScale(property), screenMaterial.GetTextureOffset(property));
    }

    private void ApplyNativeTextureMapping(bool? horizontalScaleNegative, bool? verticalScaleNegative)
    {
        Vector2 scale = idleTextureScale;
        Vector2 offset = idleTextureOffset;
        TransformTextureMapping(ref scale, ref offset, horizontalScaleNegative, verticalScaleNegative);
        screenMaterial.mainTextureScale = scale;
        screenMaterial.mainTextureOffset = offset;

        foreach (KeyValuePair<string, TextureMapping> property in idlePropertyMappings)
        {
            scale = property.Value.Scale;
            offset = property.Value.Offset;
            TransformTextureMapping(ref scale, ref offset, horizontalScaleNegative, verticalScaleNegative);
            if (!screenMaterial.HasProperty(property.Key)) continue;
            screenMaterial.SetTextureScale(property.Key, scale);
            screenMaterial.SetTextureOffset(property.Key, offset);
        }
    }

    private static void TransformTextureMapping(ref Vector2 scale, ref Vector2 offset,
        bool? horizontalScaleNegative, bool? verticalScaleNegative)
    {
        if (horizontalScaleNegative.HasValue)
        {
            float lower = Mathf.Min(offset.x, offset.x + scale.x);
            float upper = Mathf.Max(offset.x, offset.x + scale.x);
            scale.x = (horizontalScaleNegative.Value ? -1f : 1f) * Mathf.Abs(scale.x);
            offset.x = horizontalScaleNegative.Value ? upper : lower;
        }
        if (verticalScaleNegative.HasValue)
        {
            float lower = Mathf.Min(offset.y, offset.y + scale.y);
            float upper = Mathf.Max(offset.y, offset.y + scale.y);
            scale.y = (verticalScaleNegative.Value ? -1f : 1f) * Mathf.Abs(scale.y);
            offset.y = verticalScaleNegative.Value ? upper : lower;
        }
    }

    private void RefreshLiveScreenMaterial()
    {
        if (targetRenderer == null || materialIndex < 0 || materialIndex >= targetRenderer.sharedMaterials.Length) return;
        Material live = targetRenderer.sharedMaterials[materialIndex];
        if (live != null && live != screenMaterial)
        {
            screenMaterial = live;
            screenMaterialWasReplaced = true;
        }
    }

    private bool IsArtworkOverrideMaterial()
    {
        if (screenMaterial == null || artworkOverrideMaterial == null) return false;
        if (screenMaterial == artworkOverrideMaterial) return true;
        if (screenMaterial.shader != artworkOverrideMaterial.shader) return false;
        return string.Equals(NormalizeMaterialName(screenMaterial.name),
            NormalizeMaterialName(artworkOverrideMaterial.name), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeMaterialName(string name)
    {
        const string instanceSuffix = " (Instance)";
        if (string.IsNullOrEmpty(name)) return string.Empty;
        while (name.EndsWith(instanceSuffix, StringComparison.Ordinal))
            name = name.Substring(0, name.Length - instanceSuffix.Length);
        return name;
    }

    private void ApplyGlow()
    {
        if (glow != null) glow.intensity = Core.AmbientGlow.Value &&
            ((IsExternallyClaimed && externalTexture != null) || (powered && videos.Count > 0))
            ? 1.2f : 0f;
    }

    private void SampleGlow()
    {
        Texture sourceTexture = ActivePlaybackTexture;
        if (sourceTexture == null) return;
        glowSample ??= new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32);
        glowPixels ??= new Texture2D(4, 4, TextureFormat.RGB24, false);
        Graphics.Blit(sourceTexture, glowSample);
        RenderTexture previous = RenderTexture.active;
        RenderTexture.active = glowSample;
        glowPixels.ReadPixels(new Rect(0, 0, 4, 4), 0, 0);
        glowPixels.Apply(false);
        RenderTexture.active = previous;
        Color[] pixels = glowPixels.GetPixels();
        if (pixels.Length == 0) return;
        Color average = pixels.Aggregate(Color.black, (sum, pixel) => sum + pixel) / pixels.Length;
        glow.color = Color.Lerp(glow.color, average.maxColorComponent < 0.05f ? Color.white : average, 0.4f);
    }

    private string FormatTime() => player?.isPrepared == true ? $"{Format(player.time)} / {Format(player.length)}" : "Not ready";
    private Texture ActivePlaybackTexture => IsExternallyClaimed
        ? externalTexture
        : temporaryLeader != null ? temporaryLeader.player?.texture : player?.texture;
    private static string Format(double seconds) => $"{Math.Floor(seconds / 60):0}:{Math.Floor(seconds % 60):00}";

    private void RestoreState()
    {
        if (!Core.ResumePlayback.Value) return;
        TVSaveEntry saved = TVStateStore.Load(stateKey);
        if (saved?.VideoFiles == null || saved.VideoFiles.Count == 0) return;
        videos = saved.VideoFiles.Where(IsPlayableSource).ToList();
        if (videos.Count == 0) return;
        currentIndex = Mathf.Clamp(saved.CurrentIndex, 0, videos.Count - 1);
        brightness = Mathf.Clamp(saved.Brightness, 0f, 3f);
        volume = Mathf.Clamp01(saved.Volume);
        powered = saved.IsOn;
        loop = saved.IsLooping;
        if (NeedsWebResolver(videos[currentIndex])) StartCoroutine(ResolveAndPlayNetworkUrl(videos[currentIndex], saved.PlaybackTime));
        else LoadCurrent(saved.PlaybackTime);
        if (!powered) player.prepareCompleted += prepared => prepared.Pause();
    }

    private static bool IsPlayableSource(string source) => File.Exists(source) ||
        (Uri.TryCreate(source, UriKind.Absolute, out Uri uri) &&
         (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));

    private void SaveState()
    {
        if (temporaryPlayback || IsExternallyClaimed) return;
        if (string.IsNullOrWhiteSpace(stateKey)) return;
        TVStateStore.Save(stateKey, new TVSaveEntry
        {
            VideoFiles = new List<string>(videos), CurrentIndex = currentIndex,
            PlaybackTime = player?.isPrepared == true ? player.time : 0,
            Brightness = brightness, Volume = volume, IsOn = powered, IsLooping = loop
        });
    }

    private void OnDestroy()
    {
        activeExternalClaim = 0;
        externalSnapshot = null;
        externalTexture = null;
        externalTextureFlipVertically = false;
        externalTextureFlipHorizontally = false;
        externalTextureHasHorizontalOverride = false;
        externalTextureHorizontalScaleNegative = false;
        externalTextureHasVerticalOverride = false;
        externalTextureVerticalScaleNegative = false;
        SaveState();
        All.Remove(this);
        if (glowSample != null) { glowSample.Release(); Destroy(glowSample); }
        if (glowPixels != null) Destroy(glowPixels);
        if (screenMaterial != null) Destroy(screenMaterial);
    }
}

internal sealed class TVPlaybackSnapshot
{
    internal List<string> Videos;
    internal int CurrentIndex;
    internal double PlaybackTime;
    internal float Volume;
    internal float Brightness;
    internal bool Powered;
    internal bool Loop;
    internal bool WasPlaying;
}

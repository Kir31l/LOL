using Fusion;
using Fusion.Addons.Physics;
using Fusion.Sockets;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.SceneManagement;

/// <summary>
/// Handles create / join / disconnect flow via Photon Fusion.
/// Attach to a persistent GameObject that survives between scenes.
/// </summary>
public class ConnectionManager : MonoBehaviour, INetworkRunnerCallbacks
{
    [Header("Player (prefab with NetworkObject + NetworkPlayer)")]
    [SerializeField] private GameObject playerPrefab;

    [Header("Fusion")]
    [SerializeField] private int maxPlayers = 4;

    [Header("Feedback (optional)")]
    [SerializeField] private BitmapText statusText;

    /// <summary>The active Fusion runner (null when disconnected).</summary>
    public static NetworkRunner Runner { get; private set; }

    /// <summary>4-digit room code displayed to players.</summary>
    public static string LobbyCode { get; private set; } = "";

    private bool isConnecting;
    private bool gameStarted;
    private System.Collections.Generic.List<PlayerRef> pendingSpawns = new();

    // ─── Input Buffer ────────────────────────────────────────
    // The Input System processes events during Update(), but Fusion's OnInput runs in
    // FixedUpdate. We sample input in Update() and store it here so OnInput always has
    // the latest state. Key state is also mirrored from raw OS events (see OnInputSystemEvent)
    // as a fallback for Unity 6's FastKeyboard backend, which can report sub-threshold values.
    private static NetworkInputData _bufferedInput = new();
    private static bool _hasBufferedInput = false;

    private static bool KeyDown(Keyboard kb, Key key) => kb[key].ReadValue() > 0.1f;

    private static readonly System.Collections.Generic.Dictionary<Key, float> _rawKeyValues = new();

    private void Awake()
    {
        DontDestroyOnLoad(gameObject);
        InputSystem.onEvent += OnInputSystemEvent;
    }

    private void OnDestroy()
    {
        InputSystem.onEvent -= OnInputSystemEvent;
    }

    // Tracks individual key values straight from OS-level state events.
    private void OnInputSystemEvent(InputEventPtr eventPtr, InputDevice device)
    {
        if (device is not Keyboard keyboard) return;
        if (eventPtr.type != StateEvent.Type && eventPtr.type != DeltaStateEvent.Type) return;

        try
        {
            foreach (var keyCode in new[] { Key.D, Key.A, Key.Space, Key.W, Key.UpArrow, Key.DownArrow, Key.LeftArrow, Key.RightArrow })
            {
                var ctrl = keyboard[keyCode];
                if (ctrl != null && ctrl.ReadUnprocessedValueFromEvent(eventPtr, out float val))
                    _rawKeyValues[keyCode] = val;
            }
        }
        catch { /* event may not contain these controls */ }
    }

    private static bool RawKeyDown(Key key)
        => _rawKeyValues.TryGetValue(key, out float val) && val > 0.1f;

    private void Update()
    {
        var keyboard = Keyboard.current;
        if (keyboard == null)
        {
            _hasBufferedInput = false;
            return;
        }

        _bufferedInput.HorizontalDirection = 0f;
        if (KeyDown(keyboard, Key.D) || KeyDown(keyboard, Key.RightArrow))
            _bufferedInput.HorizontalDirection = 1f;
        if (KeyDown(keyboard, Key.A) || KeyDown(keyboard, Key.LeftArrow))
            _bufferedInput.HorizontalDirection = -1f;
        _bufferedInput.Buttons.Set(MyButtons.Jump, KeyDown(keyboard, Key.Space));
        _hasBufferedInput = true;
    }

    private void Start()
    {
        // Auto-find a status text if none assigned.
        if (statusText != null) return;

        var allTexts = FindObjectsByType<BitmapText>(FindObjectsSortMode.None);
        foreach (var t in allTexts)
        {
            if (t.gameObject.name.Contains("CODE") || t.gameObject.name.Contains("Status"))
            {
                statusText = t;
                return;
            }
        }
        if (allTexts.Length > 0)
            statusText = allTexts[0];
    }

    // ─── Host ────────────────────────────────────────────────

    /// <summary>Create a new game as the host (server + local client).</summary>
    public async void CreateGame()
    {
        if (isConnecting) { SetStatus("Already connecting, please wait..."); return; }
        isConnecting = true;
        SetStatus("Initializing...");
        ResetLocalMatchState();

        try
        {
            string code = Random.Range(1000, 10000).ToString();
            var runner = CreateRunner();

            SetStatus("Starting host...");
            var args = new StartGameArgs
            {
                GameMode = GameMode.Host,
                SessionName = code,
                PlayerCount = maxPlayers,
                SceneManager = runner.GetComponent<INetworkSceneManager>(),
                ObjectProvider = runner.GetComponent<INetworkObjectProvider>(),
            };

            var result = await runner.StartGame(args);
            if (!result.Ok)
                throw new System.Exception($"Failed to start game: {result.ShutdownReason}");

            Runner = runner;
            LobbyCode = code;
            SetStatus($"YOUR CODE: {code}");

            // Load the lobby scene; clients sync automatically via the NetworkSceneManager.
            await runner.LoadScene(SceneRef.FromIndex(1), LoadSceneMode.Single);
        }
        catch (System.Exception e)
        {
            SetStatus($"ERROR: {e.Message}");
            Debug.LogError($"[ConnectionManager] Create game failed: {e}");
            Cleanup();
        }
        finally
        {
            isConnecting = false;
        }
    }

    // ─── Client ──────────────────────────────────────────────

    /// <summary>Join an existing game via a 4-digit room code.</summary>
    public async void JoinGame(string code)
    {
        if (isConnecting) { SetStatus("Already connecting, please wait..."); return; }
        isConnecting = true;
        SetStatus("Initializing...");
        ResetLocalMatchState();

        try
        {
            var runner = CreateRunner();

            SetStatus($"Connecting to {code}...");
            var args = new StartGameArgs
            {
                GameMode = GameMode.Client,
                SessionName = code,
                SceneManager = runner.GetComponent<INetworkSceneManager>(),
                ObjectProvider = runner.GetComponent<INetworkObjectProvider>(),
            };

            var result = await runner.StartGame(args);
            if (!result.Ok)
                throw new System.Exception($"Failed to join game: {result.ShutdownReason}");

            Runner = runner;
        }
        catch (System.Exception e)
        {
            SetStatus($"ERROR: {e.Message}");
            Debug.LogError($"[ConnectionManager] Join game failed: {e}");
            Cleanup();
        }
        finally
        {
            isConnecting = false;
        }
    }

    /// <summary>Builds the Fusion runner with the scene manager, object provider, and physics addon.</summary>
    private NetworkRunner CreateRunner()
    {
        var go = new GameObject("Fusion Runner");
        DontDestroyOnLoad(go);

        var runner = go.AddComponent<NetworkRunner>();
        go.AddComponent<NetworkSceneManagerDefault>();
        go.AddComponent<NetworkObjectProviderDefault>();

        // Clients must simulate physics forward; the default (Disabled) means they never do.
        var physics2D = go.AddComponent<RunnerSimulatePhysics2D>();
        physics2D.ClientPhysicsSimulation = ClientPhysicsSimulation.SimulateForward;

        runner.AddCallbacks(this);
        return runner;
    }

    /// <summary>Resets per-match local HUD state so a new session starts clean.</summary>
    private static void ResetLocalMatchState()
    {
        ScoreManager.Reset();
        LivesManager.Reset();
    }

    // ─── Disconnect ──────────────────────────────────────────

    /// <summary>Disconnect and return to the menu scene.</summary>
    public void Disconnect()
    {
        Cleanup();
        SceneManager.LoadScene("menu");
    }

    private void Cleanup()
    {
        if (Runner != null)
        {
            Runner.Shutdown();
            if (Runner != null && Runner.gameObject != null)
                Destroy(Runner.gameObject);
            Runner = null;
        }
        LobbyCode = "";
        isConnecting = false;
        gameStarted = false;
        pendingSpawns.Clear();
    }

    // ─── INetworkRunnerCallbacks ─────────────────────────────

    public void OnPlayerJoined(NetworkRunner runner, PlayerRef player)
    {
        if (!runner.IsServer) return;

        // Defer the spawn until the (physics-enabled) lobby scene has loaded.
        if (!gameStarted)
        {
            pendingSpawns.Add(player);
            return;
        }

        SpawnPlayer(runner, player);
    }

    private void SpawnPlayer(NetworkRunner runner, PlayerRef player)
    {
        if (playerPrefab == null)
        {
            Debug.LogError("[ConnectionManager] playerPrefab not assigned!");
            return;
        }

        var prefabNO = playerPrefab.GetComponent<NetworkObject>();
        if (prefabNO == null)
        {
            Debug.LogError($"[ConnectionManager] Prefab '{playerPrefab.name}' has no NetworkObject!");
            return;
        }

        // Spawn above the floor; gravity drops the player onto it.
        Vector3 spawnPos = new Vector3(0f, 2f, 0f);
        var spawned = runner.Spawn(prefabNO, spawnPos, Quaternion.identity, player);
        if (spawned == null)
            Debug.LogError("[ConnectionManager] runner.Spawn returned null!");
    }

    public void OnPlayerLeft(NetworkRunner runner, PlayerRef player)
    {
        if (!runner.IsServer) return;

        foreach (var netPlayer in FindObjectsByType<NetworkPlayer>(FindObjectsSortMode.None))
        {
            if (netPlayer.Object != null && netPlayer.Object.InputAuthority == player)
            {
                runner.Despawn(netPlayer.Object);
                break;
            }
        }
    }

    public void OnInput(NetworkRunner runner, NetworkInput input)
    {
        // Priority 1: buffered input sampled in Update().
        if (_hasBufferedInput)
        {
            input.Set(_bufferedInput);
            return;
        }

        // Priority 2: raw OS-event key tracker.
        var data = new NetworkInputData();
        if (RawKeyDown(Key.D) || RawKeyDown(Key.RightArrow))
            data.HorizontalDirection = 1f;
        if (RawKeyDown(Key.A) || RawKeyDown(Key.LeftArrow))
            data.HorizontalDirection = -1f;
        data.Buttons.Set(MyButtons.Jump, RawKeyDown(Key.Space));

        // Priority 3: direct device read (keyboard, then gamepad).
        if (data.HorizontalDirection == 0f && !data.Buttons.IsSet(MyButtons.Jump))
        {
            var keyboard = Keyboard.current;
            if (keyboard != null)
            {
                if (KeyDown(keyboard, Key.D) || KeyDown(keyboard, Key.RightArrow))
                    data.HorizontalDirection = 1f;
                if (KeyDown(keyboard, Key.A) || KeyDown(keyboard, Key.LeftArrow))
                    data.HorizontalDirection = -1f;
                data.Buttons.Set(MyButtons.Jump, KeyDown(keyboard, Key.Space));
            }
            else
            {
                var gamepad = Gamepad.current;
                if (gamepad != null)
                {
                    data.HorizontalDirection = gamepad.leftStick.ReadValue().x;
                    data.Buttons.Set(MyButtons.Jump, gamepad.buttonSouth.isPressed);
                }
            }
        }

        input.Set(data);
    }

    public void OnInputMissing(NetworkRunner runner, PlayerRef player, NetworkInput input) { }

    public void OnShutdown(NetworkRunner runner, ShutdownReason shutdownReason)
    {
        if (runner == Runner)
            Runner = null;
    }

    public void OnConnectedToServer(NetworkRunner runner) { }

    public void OnDisconnectedFromServer(NetworkRunner runner, NetDisconnectReason reason)
    {
        Cleanup();
    }

    public void OnConnectRequest(NetworkRunner runner, NetworkRunnerCallbackArgs.ConnectRequest request, byte[] token)
    {
        // LAN prototype: accept every connection (no authentication).
        request.Accept();
    }

    public void OnConnectFailed(NetworkRunner runner, NetAddress remoteAddress, NetConnectFailedReason reason)
    {
        Debug.LogError($"[ConnectionManager] Connect failed: {reason}");
    }

    public void OnUserSimulationMessage(NetworkRunner runner, SimulationMessagePtr message) { }
    public void OnSessionListUpdated(NetworkRunner runner, System.Collections.Generic.List<SessionInfo> sessionList) { }
    public void OnCustomAuthenticationResponse(NetworkRunner runner, System.Collections.Generic.Dictionary<string, object> data) { }
    public void OnHostMigration(NetworkRunner runner, HostMigrationToken hostMigrationToken) { }

    public void OnObjectEnterAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }
    public void OnObjectExitAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }

    public void OnReliableDataReceived(NetworkRunner runner, PlayerRef player, ReliableKey key, System.ArraySegment<byte> data) { }
    public void OnReliableDataProgress(NetworkRunner runner, PlayerRef player, ReliableKey key, float progress) { }

    public void OnSceneLoadDone(NetworkRunner runner)
    {
        // Lobby (with physics/colliders) is now active — spawn any deferred players.
        gameStarted = true;

        if (runner.IsServer && pendingSpawns.Count > 0)
        {
            foreach (var player in pendingSpawns)
                SpawnPlayer(runner, player);
            pendingSpawns.Clear();
        }
    }

    public void OnSceneLoadStart(NetworkRunner runner) { }

    // ─── Helpers ─────────────────────────────────────────────

    private void SetStatus(string msg)
    {
        if (statusText != null)
            statusText.SetText(msg);
    }
}

using System;
using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;
using NitroxClient.Communication.Abstract;
using NitroxClient.Communication.Exceptions;
using NitroxClient.Communication.MultiplayerSession;
using NitroxClient.GameLogic.PlayerLogic.PlayerPreferences;
using NitroxClient.MonoBehaviours.Gui.InGame;
using NitroxClient.MonoBehaviours.Gui.MainMenu.ServersList;
using Nitrox.Model.Core;
using Nitrox.Model.DataStructures;
using Nitrox.Model.Helper;
using Nitrox.Model.MultiplayerSession;
using Nitrox.Model.Networking.P2P;
using Nitrox.Model.Subnautica.DataStructures;
using Nitrox.Model.Subnautica.MultiplayerSession;
using UnityEngine;
using Object = UnityEngine.Object;

namespace NitroxClient.MonoBehaviours.Gui.MainMenu.ServerJoin;

public static class JoinServerBackend
{
    private static PlayerPreferenceManager preferencesManager;
    private static PlayerPreference activePlayerPreference;
    private static IMultiplayerSession multiplayerSession;

    private static GameObject multiplayerClient;

    private static string serverIp;
    private static int serverPort;

    /// <summary>
    ///     Set if connected through P2P, in which case <see cref="serverIp" /> and <see cref="serverPort" /> are the local end of
    ///     the tunnel.
    /// </summary>
    private static InviteCode? inviteCode;

    /// <summary>
    ///     The local end of a tunnel is different each time, so it can't identify the server.
    /// </summary>
    private static string PreferenceKey => inviteCode != null ? $"p2p:{inviteCode.HostId}" : serverIp;

    public static void RequestSessionReservation(string playerName, Color playerColor)
    {
        preferencesManager.SetPreference(PreferenceKey, new PlayerPreference(playerName, playerColor));

        Optional<string> opPassword = MainMenuEnterPasswordPanel.LastEnteredPassword;
        AuthenticationContext authenticationContext = new(playerName, opPassword);

        multiplayerSession.RequestSessionReservation(new PlayerSettings(playerColor.ToDto()), authenticationContext);
    }

    private static void SessionConnectionStateChangedHandler(IMultiplayerSessionConnectionState state)
    {
        switch (state.CurrentStage)
        {
            case MultiplayerSessionConnectionStage.ESTABLISHING_SERVER_POLICY:
                Log.Info("Requesting session policy info");
                Log.InGame(Language.main.Get("Nitrox_RequestingSessionPolicy"));
                break;

            case MultiplayerSessionConnectionStage.AWAITING_RESERVATION_CREDENTIALS:
                Color.RGBToHSV(activePlayerPreference.PreferredColor(), out float hue, out float saturation, out float brightness); // HSV => Hue Saturation Value, HSB => Hue Saturation Brightness
                MainMenuJoinServerPanel.Instance.UpdatePlayerPanelValues(activePlayerPreference.PlayerName, new Vector3(hue, saturation, brightness));

                if (multiplayerSession.SessionPolicy.RequiresServerPassword)
                {
                    Log.Info("Waiting for server password input");
                    Log.InGame(Language.main.Get("Nitrox_WaitingPassword"));
                    MainMenuEnterPasswordPanel.ResetLastEnteredPassword();
                    MainMenuRightSide.main.OpenGroup(MainMenuEnterPasswordPanel.NAME);
                    MainMenuEnterPasswordPanel.Instance.FocusPasswordField();
                    break;
                }

                Log.Info("Waiting for user input");
                Log.InGame(Language.main.Get("Nitrox_WaitingUserInput"));
                MainMenuRightSide.main.OpenGroup(MainMenuJoinServerPanel.NAME);
                MainMenuJoinServerPanel.Instance.FocusNameInputField();
                break;

            case MultiplayerSessionConnectionStage.SESSION_RESERVED:
                Log.Info("Launching game");
                Log.InGame(Language.main.Get("Nitrox_LaunchGame"));
                multiplayerSession.ConnectionStateChanged -= SessionConnectionStateChangedHandler;
                preferencesManager.Save();
                StartGame();
                break;

            case MultiplayerSessionConnectionStage.SESSION_RESERVATION_REJECTED:
                Log.Info("Reservation rejected");
                Log.InGame(Language.main.Get("Nitrox_RejectedSessionPolicy"));

                MultiplayerSessionReservationState reservationState = multiplayerSession.Reservation.ReservationState;

                string reservationRejectionNotification = reservationState.Describe();
                string? rejectionReason = multiplayerSession.Reservation.RejectionReason;
                if (!string.IsNullOrEmpty(rejectionReason))
                {
                    reservationRejectionNotification += $"\n{rejectionReason}";
                }

                if (reservationState.HasStateFlag(MultiplayerSessionReservationState.PLAYER_BANNED))
                {
                    // Reconnecting can't clear a ban, so send the player back to the server list instead of
                    // retrying the reservation (which would just re-show this same message).
                    StopMultiplayerClient();
                    MainMenuNotificationPanel.ShowMessage(reservationRejectionNotification, MainMenuServerListPanel.NAME);
                    break;
                }

                MainMenuNotificationPanel.ShowMessage(reservationRejectionNotification, null, () =>
                {
                    if (inviteCode != null && !P2PTunnel.IsOpen)
                    {
                        InviteCode code = inviteCode;
                        StopMultiplayerClient();
                        MainMenuNotificationPanel.ShowLoading();
                        _ = StartMultiplayerClientAsync(code);
                        return;
                    }
                    multiplayerSession.Disconnect();
                    multiplayerSession.ConnectAsync(serverIp, serverPort);
                });

                break;

            case MultiplayerSessionConnectionStage.DISCONNECTED:
                Log.Info(Language.main.Get("Nitrox_DisconnectedSession"));
                break;
        }
    }

    public static Task StartMultiplayerClientAsync(IPAddress ip, int port)
    {
        P2PTunnel.Close();
        return StartMultiplayerClientAsync(ip, port, null);
    }

    /// <summary>
    ///     Joins a server through P2P, which works without port forwarding.
    /// </summary>
    public static async Task StartMultiplayerClientAsync(InviteCode code)
    {
        int port;
        try
        {
            port = await P2PTunnel.OpenAsync(code);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unable to connect through P2P");
            string msg = Language.main.Get(GetMessageKey((ex as P2PException)?.Error));
            Log.InGame(msg);
            MainMenuNotificationPanel.ShowMessage(msg, MainMenuServerListPanel.NAME);
            return;
        }
        await StartMultiplayerClientAsync(IPAddress.Loopback, port, code);

        static string GetMessageKey(P2PError? error) => error switch
        {
            P2PError.UNAVAILABLE => "Nitrox_P2P_Unavailable",
            P2PError.LOGIN_FAILED => "Nitrox_P2P_LoginFailed",
            P2PError.HOST_UNREACHABLE => "Nitrox_P2P_HostUnreachable",
            P2PError.DIRECT_CONNECTION_FAILED => "Nitrox_P2P_DirectConnectionFailed",
            P2PError.REFUSED_BY_HOST => "Nitrox_P2P_RefusedByHost",
            P2PError.OWN_INVITE_CODE => "Nitrox_P2P_OwnInviteCode",
            _ => "Nitrox_P2P_ConnectionFailed"
        };
    }

    private static async Task StartMultiplayerClientAsync(IPAddress ip, int port, InviteCode? code)
    {
        inviteCode = code;
        serverIp = ip.ToString();
        serverPort = port;
        NitroxServiceLocator.BeginNewLifetimeScope();

        preferencesManager = NitroxServiceLocator.LocateService<PlayerPreferenceManager>();
        activePlayerPreference = preferencesManager.GetPreference(PreferenceKey);
        multiplayerSession = NitroxServiceLocator.LocateService<IMultiplayerSession>();

        if (!multiplayerClient)
        {
            multiplayerClient = new GameObject("Nitrox Multiplayer Client");
            multiplayerClient.AddComponent<Multiplayer>();
            multiplayerSession.ConnectionStateChanged += SessionConnectionStateChangedHandler;
        }

        try
        {
            await multiplayerSession.ConnectAsync(serverIp, serverPort);
        }
        catch (ClientConnectionFailedException ex) when (inviteCode != null)
        {
            Log.Error(ex, "Connected to the host through P2P but the server didn't answer");
            string msg = Language.main.Get("Nitrox_P2P_ConnectionFailed");
            Log.InGame(msg);
            StopMultiplayerClient();
            MainMenuNotificationPanel.ShowMessage(msg, MainMenuServerListPanel.NAME);
        }
        catch (ClientConnectionFailedException ex)
        {
            Log.ErrorSensitive("Unable to contact the remote server at: {ip}:{port}", serverIp, serverPort);
            string msg = $"{Language.main.Get("Nitrox_UnableToConnect")} {serverIp}:{serverPort}";

            if (ip.IsLocalhost())
            {
                if (Process.GetProcessesByName("Nitrox.Server.Subnautica").Length == 0)
                {
                    Log.Error("No server process was found while address was localhost");
                    msg += $"\n{Language.main.Get("Nitrox_StartServer")}";
                }
                else
                {
                    Log.Error(ex);
                    msg += $"\n{Language.main.Get("Nitrox_FirewallInterfering")}";
                }
            }

            Log.InGame(msg);
            StopMultiplayerClient();
            MainMenuNotificationPanel.ShowMessage(msg, MainMenuServerListPanel.NAME);
        }
    }

    /// <summary>
    /// This method starts a connection with the provided server but leaves handling the session negotiation for the caller.
    /// </summary>
    public static async Task StartDetachedMultiplayerClientAsync(IPAddress ip, int port, MultiplayerSessionConnectionStateChangedEventHandler sessionHandler)
    {
        multiplayerClient = new GameObject("Nitrox Multiplayer Client");
        Task task = StartMultiplayerClientAsync(ip, port);
        multiplayerClient.AddComponent<Multiplayer>();
        multiplayerSession.ConnectionStateChanged += sessionHandler;
        await task;
    }

    public static void StartGame()
    {
#pragma warning disable CS0618 // God Damn it UWE...
        Multiplayer.SubnauticaLoadingStarted();
        IEnumerator startNewGame = uGUI_MainMenu.main.StartNewGame(GameMode.Survival);
#pragma warning restore CS0618 // God damn it UWE...
        UWE.CoroutineHost.StartCoroutine(startNewGame);
        TopRightWatermarkText.Initialize();
    }

    public static void StopMultiplayerClient()
    {
        // First, because there's no client yet while connecting through P2P. It stays open long enough to disconnect from the server.
        P2PTunnel.Close();

        if (!multiplayerClient || !Multiplayer.Main)
        {
            return;
        }

        if (multiplayerSession.CurrentState.CurrentStage != MultiplayerSessionConnectionStage.DISCONNECTED)
        {
            multiplayerSession.Disconnect();
        }
        multiplayerSession.ConnectionStateChanged -= SessionConnectionStateChangedHandler;

        Multiplayer.Main.StopCurrentSession();
        NitroxServiceLocator.EndCurrentLifetimeScope(); //Always do this last.

        Object.Destroy(multiplayerClient);
        multiplayerClient = null;
    }
}

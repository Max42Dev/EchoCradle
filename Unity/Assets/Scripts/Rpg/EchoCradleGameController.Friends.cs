using System.Threading.Tasks;
using UnityEngine;
using Screen = UnityEngine.Device.Screen;

namespace EchoCradle.Rpg
{
    /// <summary>The panel to let friends in (F6), and the part of the main menu to join one.</summary>
    public sealed partial class EchoCradleGameController
    {
        private const string JoinName = "multiplayer.name", JoinConcept = "multiplayer.concept", JoinInvitation = "multiplayer.invitation", HostPort = "multiplayer.port";

        private bool _joinOpen;

        /// <summary>Automated play-tests: opens or closes what the player opens with F6 or in the main menu.</summary>
        public void ShowFriendsForTest()
        {
            if (_phase == GamePhase.MainMenu) _joinOpen = !_joinOpen;
            else ToggleTab(HudTab.Friends);
        }
        private string _joinInvitation, _joinName, _joinConcept, _hostPort, _friendsMessage = "";

        private void LoadFriendsFields()
        {
            if (_joinName != null) return;
            _joinInvitation = PlayerPrefs.GetString(JoinInvitation, "");
            _joinName = PlayerPrefs.GetString(JoinName, "");
            _joinConcept = PlayerPrefs.GetString(JoinConcept, "");
            _hostPort = PlayerPrefs.GetInt(HostPort, DefaultMultiplayerPort).ToString();
        }

        /// <summary>Returns the y below it.</summary>
        private float DrawJoinMenu(float x, float y, float width)
        {
            LoadFriendsFields();
            if (GUI.Button(new Rect(x, y, width, 40f), _joinOpen ? "Join a friend's game  \u25B2" : "Join a friend's game  \u25BC", _buttonStyle))
            {
                _joinOpen = !_joinOpen;
                _friendsMessage = "";
            }
            y += 48f;
            if (!_joinOpen) return y;
            const float label = 130f;
            string Field(string name, string text, int most)
            {
                GUI.Label(new Rect(x, y + 4f, label, 24f), name, _feedStyle);
                string typed = GUI.TextField(new Rect(x + label, y, width - label, 30f), text, most, _inputStyle);
                y += 34f;
                return typed;
            }
            _joinInvitation = Field("Invitation:", _joinInvitation, 200);
            _joinName = Field("Your name:", _joinName, 40);
            _joinConcept = Field("You are:", _joinConcept, 140);
            if (GUI.Button(new Rect(x + label, y, 160f, 32f), "Join", _buttonStyle)) _ = JoinFromMenuAsync();
            if (_friendsMessage.Length > 0) y = Mathf.Max(y + 32f, DrawText(x + label + 170f, y, width - label - 170f, _friendsMessage, _feedStyle));
            else y += 32f;
            return y + 10f;
        }

        private async Task JoinFromMenuAsync()
        {
            PlayerPrefs.SetString(JoinInvitation, _joinInvitation);
            PlayerPrefs.SetString(JoinName, _joinName);
            PlayerPrefs.SetString(JoinConcept, _joinConcept);
            _friendsMessage = await JoinFriendAsync(_joinInvitation, _joinName, _joinConcept);
        }

        private async Task OpenFromPanelAsync(int port)
        {
            PlayerPrefs.SetInt(HostPort, port);
            _friendsMessage = "Opening…";
            _friendsMessage = await OpenToFriendsAsync(port);
        }

        /// <summary>Returns the height the content needs.</summary>
        private float DrawFriends(Rect rect)
        {
            LoadFriendsFields();
            float x = rect.x + 12f, width = rect.width - 24f;
            GUI.Label(new Rect(x, rect.y + 8f, width, 28f), "Playing with friends", _buttonStyle);
            float y = rect.y + 44f;
            if (_friend != null)
                y = DrawText(x, y, width, $"You are in the world of {_friend.Welcome?.HostName}. It is saved on the host's PC.", _feedStyle) + 8f;
            else if (_host == null)
            {
                y = DrawText(x, y, width, "Friends can join this world, each on an own PC. The PCs share the work of the AI models. " +
                    "Your PC opens one port; the others need nothing.", _feedStyle) + 8f;
                GUI.Label(new Rect(x, y + 4f, 50f, 24f), "Port:", _feedStyle);
                GUI.SetNextControlName("PortBox");
                _hostPort = DrawTextField(new Rect(x + 50f, y, 90f, 30f), _hostPort, 5, _inputStyle);
                bool valid = int.TryParse(_hostPort, out int port) && port > 0 && port <= 65535;
                GUI.enabled = valid && !_opening;
                if (DrawButton(new Rect(x + 150f, y, width - 150f, 30f), "Let friends join", _buttonStyle)) _ = OpenFromPanelAsync(port);
                GUI.enabled = true;
                y += 38f;
            }
            else
            {
                string invitation = Invitation;
                y = DrawText(x, y, width, "Send your friends this invitation. It works in your home network:", _feedStyle) + 4f;
                y = DrawText(x, y, width, invitation, _bannerStyle, 30f) + 4f;
                if (DrawButton(new Rect(x, y, width * 0.5f - 4f, 30f), "Copy")) GUIUtility.systemCopyBuffer = invitation;
                if (DrawButton(new Rect(x + width * 0.5f + 4f, y, width * 0.5f - 4f, 30f), "Close the game to friends"))
                {
                    LeaveMultiplayer();
                    return y + 40f;
                }
                y = DrawText(x, y + 38f, width, $"Over the internet: replace the address before the \":\" with your public one, and forward TCP port {_line.Port} " +
                    "in your router to this PC. When Windows asks, allow Python to accept connections. Only who has the code can come in.", _feedStyle) + 8f;
            }
            if (_friendsMessage.Length > 0) y = DrawText(x, y, width, _friendsMessage, _feedStyle) + 8f;
            if (!PlaysWithOthers) return y;

            string me = _repo.PlayerId;
            foreach (CharacterRecord player in _repo.PlayersHere())
            {
                string place = _repo.Regions.TryGetValue(player.RegionId ?? "", out RegionRecord region) ? region.Name : "";
                string line = $"{player.Name}{(player.Id == me ? " (you)" : "")} — {place}";
                float height = TextHeight(line, _feedStyle, width - 90f, 28f);
                GUI.Label(new Rect(x, y, width - 90f, height), line, _feedStyle);
                if (player.Id != me && DrawButton(new Rect(x + width - 80f, y, 80f, 26f), "Talk"))
                {
                    _activeNpcConversationId = player.Id;
                    _focusChatRequested = true;
                }
                y += height + 4f;
            }
            if (_host != null)
                foreach (string name in _host.Loading) y = DrawText(x, y, width, name + " is loading the world…", _feedStyle) + 4f;
            return y + 8f;
        }
    }
}

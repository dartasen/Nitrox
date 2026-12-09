using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Nitrox.Model.Packets;
using NitroxClient.Communication.Abstract;
using NitroxClient.Extensions;
using NitroxClient.GameLogic.ChatUI;
using NitroxClient.Unity.Helper;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

namespace NitroxClient.MonoBehaviours.Gui.Chat
{
    public class PlayerChat : uGUI_InputGroup
    {
        private const int LINE_CHAR_LIMIT = 255;
        private const int MESSAGES_LIMIT = 64;
        private const float TOGGLED_TRANSPARENCY = 0.4f;

        private static readonly Queue<ChatLogEntry> entries = [];
        private Image[] backgroundImages;
        private CanvasGroup canvasGroup;
        private Coroutine? fadeCoroutine;
        private TMP_InputField inputField = null!;
        private TMP_Text backgroundText = null!;
        private GameObject logEntryPrefab;
        private PlayerChatEmojiPicker? emojiPicker;
        private string lastInputText = "";

        private bool transparent;

        public static bool IsReady { get; private set; }

        public string InputText
        {
            get => inputField.text;
            set
            {
                inputField.text = value;
                inputField.stringPosition = value.Length;
            }
        }

        public string AutoCompleteText
        {
            get => backgroundText.text;
            set
            {
                if (value.Length <= inputField.text.Length)
                {
                    value = "";
                }
                backgroundText.text = value;
            }
        }

        public override void Update()
        {
            base.Update();
            if (!focused)
            {
                return;
            }
            emojiPicker?.CloseIfSelectionLost();
            if (string.IsNullOrWhiteSpace(InputText))
            {
                AutoCompleteText = "";
                return;
            }
            bool hasInputChanged = InputText != lastInputText;
            lastInputText = InputText;

            // Handle command auto complete.
            if (InputText[0] == PlayerChatManager.SERVER_COMMAND_PREFIX)
            {
                // Auto complete command names.
                if (hasInputChanged && Regex.IsMatch(InputText, @"^/\w+$"))
                {
                    string commandName = InputText.Substring(1);
                    this.Resolve<IPacketSender>().Send(new TextAutoComplete(commandName, TextAutoComplete.AutoCompleteContext.COMMAND_NAME));
                }
                if (!string.IsNullOrWhiteSpace(AutoCompleteText))
                {
                    Keyboard keyboard = Keyboard.current;
                    if (keyboard != null && (keyboard.tabKey.wasPressedThisFrame || (keyboard.rightArrowKey.wasPressedThisFrame && inputField.stringPosition == InputText.Length)))
                    {
                        InputText = AutoCompleteText;
                        AutoCompleteText = "";
                    }
                }
            }
        }

        public IEnumerator SetupChatComponents()
        {
            canvasGroup = GetComponent<CanvasGroup>();

            logEntryPrefab = GameObject.Find("ChatLogEntryPrefab");
            logEntryPrefab.AddComponent<PlayerChatLogItem>();
            logEntryPrefab.SetActive(false);

            transform.RequireTransform("Header/Opacity").GetComponent<Button>().onClick.AddListener(ToggleBackgroundTransparency);
            transform.RequireGameObject("Header/Pin").AddComponent<PlayerChatPinButton>();

            inputField = GetComponentInChildren<TMP_InputField>();
            // Selecting all text on focus made the next keystroke wipe the message whenever the field got re-focused (#2925).
            inputField.onFocusSelectAll = false;
            backgroundText = Instantiate(inputField.textComponent, inputField.textComponent.transform.parent);
            backgroundText.color = Color.gray;
            inputField.onValidateInput = OnValidateInput;
            PlayerChatInputField inputTracker = inputField.gameObject.AddComponent<PlayerChatInputField>();
            inputTracker.InputField = inputField;
            transform.RequireTransform("Input/Send").GetComponent<Button>().onClick.AddListener(PlayerChatManager.Instance.SendMessage);

            // We pick any image that's inside the chat component to have all of their opacity lowered
            backgroundImages = transform.GetComponentsInChildren<Image>();

            emojiPicker = new PlayerChatEmojiPicker(inputField,
                transform.RequireTransform("Input/Emoji").GetComponent<Button>(),
                transform.RequireTransform("EmojiPicker"),
                () => base.Select(true), Select);
            inputTracker.EmojiPicker = emojiPicker;

            yield return Yielders.WaitForEndOfFrame; //Needed so Select() works on initialization
            IsReady = true;
        }

        private char OnValidateInput(string text, int charIndex, char addedChar) =>
            addedChar switch
            {
                '\t' => '\0', // Ignore tab key. It's used for auto complete.
                _ => addedChar
            };

        public IEnumerator WriteLogEntry(string playerName, string message, Color color)
        {
            // TODO: in the future, reuse the last message as the new message to avoid the cost of Instantiate
            if (entries.Count == MESSAGES_LIMIT)
            {
                Destroy(entries.Dequeue().EntryObject);
                yield return null; // Skips one frame to ensure the object is destroyed
            }

            ChatLogEntry chatLogEntry;
            GameObject chatLogEntryObject;
            if (entries.Count != 0 && entries.Last().PlayerName == playerName)
            {
                chatLogEntry = entries.Last();
                chatLogEntry.MessageText += $"{Environment.NewLine}{message}";
                chatLogEntry.UpdateTime();
                chatLogEntryObject = chatLogEntry.EntryObject;
            }
            else
            {
                chatLogEntry = new ChatLogEntry(playerName, SanitizeMessage(message), color);
                chatLogEntryObject = Instantiate(logEntryPrefab, logEntryPrefab.transform.parent, false);
                chatLogEntry.EntryObject = chatLogEntryObject;
                entries.Enqueue(chatLogEntry);
            }

            chatLogEntryObject.GetComponent<PlayerChatLogItem>().ApplyOnPrefab(chatLogEntry);
        }

        public void Show()
        {
            PlayerChatInputField.ResetTimer();
            // Stop any existing fade to prevent race condition
            if (fadeCoroutine != null)
            {
                StopCoroutine(fadeCoroutine);
            }
            fadeCoroutine = StartCoroutine(ToggleChatFade(true));
        }

        public void Hide()
        {
            emojiPicker?.Close();
            // Stop any existing fade to prevent race condition
            if (fadeCoroutine != null)
            {
                StopCoroutine(fadeCoroutine);
            }
            fadeCoroutine = StartCoroutine(ToggleChatFade(false));
        }

        public void Select()
        {
            emojiPicker?.Close();
            base.Select(true);
            inputField.Select();
            inputField.ActivateInputField();
        }

        public override void OnReselect(bool lockMovement) => base.OnReselect(lockMovement || emojiPicker?.IsOpen == true);

        public override void OnDeselect()
        {
            emojiPicker?.Close();
            base.OnDeselect();
        }

        private static string SanitizeMessage(string message)
        {
            message = message.Trim().TrimEnd('\n').Trim();
            return message.Length < LINE_CHAR_LIMIT ? message : message.Substring(0, LINE_CHAR_LIMIT);
        }

        private void ToggleBackgroundTransparency()
        {
            float alpha = transparent ? 1f : TOGGLED_TRANSPARENCY;
            transparent = !transparent;

            foreach (Image backgroundImage in backgroundImages)
            {
                backgroundImage.CrossFadeAlpha(alpha, 0.5f, false);
            }
        }

        private IEnumerator ToggleChatFade(bool fadeIn)
        {
            if (fadeIn)
            {
                while (canvasGroup.alpha < 1f)
                {
                    canvasGroup.alpha += 0.01f;
                    yield return null;
                }
            }
            else
            {
                while (canvasGroup.alpha > 0f)
                {
                    canvasGroup.alpha -= 0.01f;
                    yield return null;
                }
            }
        }
    }
}

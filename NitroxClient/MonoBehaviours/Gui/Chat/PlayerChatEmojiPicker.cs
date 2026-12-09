using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace NitroxClient.MonoBehaviours.Gui.Chat
{
    internal sealed class PlayerChatEmojiPicker
    {
        private readonly TMP_InputField inputField;
        private readonly Button toggle;
        private readonly Transform panel;
        private readonly Action keepChatFocused;
        private readonly Action refocusInput;
        private readonly List<(Button Button, string Emoji)> options = new List<(Button, string)>();

        public bool IsOpen => panel.gameObject.activeSelf;

        public PlayerChatEmojiPicker(TMP_InputField inputField, Button toggle, Transform panel, Action keepChatFocused, Action refocusInput)
        {
            this.inputField = inputField;
            this.toggle = toggle;
            this.panel = panel;
            this.keepChatFocused = keepChatFocused;
            this.refocusInput = refocusInput;

            Button template = panel.GetComponentInChildren<Button>(true);
            TMP_SpriteAsset atlas = inputField.textComponent.spriteAsset;
            for (int index = 0; index < atlas.spriteCharacterTable.Count; index++)
            {
                uint unicode = atlas.spriteCharacterTable[index].unicode;
                if (unicode == 0 || unicode == 0xFFFE)
                {
                    continue;
                }

                string emoji = char.ConvertFromUtf32((int)unicode);
                Button option = UnityEngine.Object.Instantiate(template, panel, false);
                option.name = atlas.spriteCharacterTable[index].name;
                option.GetComponentInChildren<TMP_Text>(true).text = $"<sprite index={index}>";
                option.onClick.AddListener(() => InsertEmoji(emoji));
                option.gameObject.SetActive(true);
                options.Add((option, emoji));
            }

            toggle.onClick.AddListener(Toggle);
        }

        public void Close() => panel.gameObject.SetActive(false);

        public void CloseIfSelectionLost()
        {
            if (!IsOpen)
            {
                return;
            }

            EventSystem events = EventSystem.current;
            GameObject selection = events ? events.currentSelectedGameObject : null;
            if (!selection || (selection != toggle.gameObject && !selection.transform.IsChildOf(panel)))
            {
                Close();
            }
        }

        private void Toggle()
        {
            if (IsOpen)
            {
                Close();
                refocusInput();
                return;
            }

            string draft = inputField.text;
            (int start, int end) = GetSelection(draft);
            foreach ((Button option, string emoji) in options)
            {
                option.interactable = CanInsert(draft.Length - (end - start) + emoji.Length);
            }
            panel.gameObject.SetActive(true);
            keepChatFocused();
            toggle.Select();
        }

        private void InsertEmoji(string emoji)
        {
            string draft = inputField.text;
            (int start, int end) = GetSelection(draft);
            if (CanInsert(draft.Length - (end - start) + emoji.Length))
            {
                inputField.text = draft.Remove(start, end - start).Insert(start, emoji);
                inputField.stringPosition = start + emoji.Length;
            }
            Close();
            refocusInput();
        }

        private bool CanInsert(int length) => !inputField.readOnly && (inputField.characterLimit <= 0 || length <= inputField.characterLimit);

        private (int Start, int End) GetSelection(string draft)
        {
            int anchor = Mathf.Clamp(inputField.selectionStringAnchorPosition, 0, draft.Length);
            int focus = Mathf.Clamp(inputField.selectionStringFocusPosition, 0, draft.Length);
            return (Math.Min(anchor, focus), Math.Max(anchor, focus));
        }
    }
}

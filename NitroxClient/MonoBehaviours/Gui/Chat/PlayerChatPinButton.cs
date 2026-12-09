using NitroxClient.GameLogic.ChatUI;
using UnityEngine;
using UnityEngine.EventSystems;

namespace NitroxClient.MonoBehaviours.Gui.Chat
{
    public class PlayerChatPinButton : MonoBehaviour, IPointerDownHandler, IPointerUpHandler
    {
        private static PlayerChatManager playerChatManager;

        private Vector2 offset;
        private bool drag;

        private void Awake()
        {
            playerChatManager = PlayerChatManager.Instance;
        }

        public void OnPointerDown(PointerEventData eventData)
        {
            if (!TryGetLocalMousePosition(eventData.pressEventCamera, out Vector2 mousePosition))
            {
                return;
            }

            offset = mousePosition - (Vector2)playerChatManager.PlayerChatTransform.localPosition;
            drag = true;
            PlayerChatInputField.FreezeTime = true;
        }

        public void OnPointerUp(PointerEventData eventData)
        {
            drag = false;
            PlayerChatInputField.FreezeTime = false;
            PlayerChatInputField.ResetTimer();
        }

        private void Update()
        {
            if (drag && TryGetLocalMousePosition(GetCanvasCamera(), out Vector2 mousePosition))
            {
                playerChatManager.PlayerChatTransform.localPosition = ClampToParent(mousePosition - offset);
            }
        }

        // Converts the mouse into the chat parent's space, so any canvas scale or render mode works and no stale camera is cached.
        private bool TryGetLocalMousePosition(Camera eventCamera, out Vector2 localPosition)
        {
            RectTransform parent = (RectTransform)playerChatManager.PlayerChatTransform.parent;
            return RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, UnityEngine.Input.mousePosition, eventCamera, out localPosition);
        }

        private Camera GetCanvasCamera()
        {
            Canvas canvas = playerChatManager.PlayerChatTransform.GetComponentInParent<Canvas>().rootCanvas;
            return canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
        }

        private Vector2 ClampToParent(Vector2 position)
        {
            RectTransform chat = (RectTransform)playerChatManager.PlayerChatTransform;
            Rect bounds = ((RectTransform)chat.parent).rect;
            Rect size = chat.rect;
            position.x = Mathf.Clamp(position.x, bounds.xMin - size.xMin, bounds.xMax - size.xMax);
            position.y = Mathf.Clamp(position.y, bounds.yMin - size.yMin, bounds.yMax - size.yMax);
            return position;
        }
    }
}

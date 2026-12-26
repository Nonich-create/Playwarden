using UnityEngine;
using UnityEngine.InputSystem;

namespace UnityAiBridge.Tests.Components
{
    /// <summary>A game that moves its object while W (up) and D (right) are held, by the time of the frames, as games do.</summary>
    public class MoveProbe : MonoBehaviour
    {
        public float speed = 0.5f;

        /// <summary>Seconds of the clock in which W was down.</summary>
        public float heldSeconds;

        public int presses;

        private void Update()
        {
            var keyboard = Keyboard.current;
            if (keyboard == null)
            {
                return;
            }

            var move = Vector3.zero;
            if (keyboard.wKey.isPressed)
            {
                move.y += 1;
                heldSeconds += Time.unscaledDeltaTime;
            }

            if (keyboard.dKey.isPressed)
            {
                move.x += 1;
            }

            presses += keyboard.wKey.wasPressedThisFrame ? 1 : 0;
            transform.position += move * (speed * Time.deltaTime);
        }
    }
}

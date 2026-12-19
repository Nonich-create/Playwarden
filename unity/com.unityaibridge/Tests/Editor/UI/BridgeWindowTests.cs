using NUnit.Framework;
using UnityAiBridge.Editor.UI;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Editor.Tests.UI
{
    /// <summary>The window as Unity knows it: its menu, its life, and what it holds on to.</summary>
    public class BridgeWindowTests
    {
        [Test]
        public void Window_is_in_the_menu_where_the_plan_puts_it()
        {
            Assert.That(BridgeWindow.MenuPath, Is.EqualTo("Window/Unity AI Bridge"));
            var method = typeof(BridgeWindow).GetMethod(nameof(BridgeWindow.Open));
            var item = (MenuItem)System.Attribute.GetCustomAttribute(method, typeof(MenuItem));
            Assert.That(item.menuItem, Is.EqualTo("Window/Unity AI Bridge"));
        }

        [Test]
        public void Window_listens_to_the_editor_only_while_it_is_open()
        {
            var before = BridgeWindow.Subscribed;
            var window = ScriptableObject.CreateInstance<BridgeWindow>();
            try
            {
                window.Show();
                Assert.That(BridgeWindow.Subscribed, Is.EqualTo(before + 1));
                window.CreateGUI();
                Assert.That(window.Panel, Is.Not.Null, "The window needs no agents to work.");
                var drawn = window.Panel.Redraws;

                window.SetVisible(false);
                BridgeActivity.Touch();
                window.Poll();
                Assert.That(window.Panel.Redraws, Is.EqualTo(drawn), "A tab that is hidden is not drawn.");

                window.SetVisible(true);
                Assert.That(window.Panel.Redraws, Is.GreaterThan(drawn));
            }
            finally
            {
                window.Close();
            }

            Assert.That(BridgeWindow.Subscribed, Is.EqualTo(before), "The subscription is released when the window closes.");
        }
    }
}

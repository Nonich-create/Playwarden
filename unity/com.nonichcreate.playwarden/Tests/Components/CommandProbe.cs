using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace Playwarden.Tests.Components
{
    /// <summary>The attribute as a game declares it: the bridge knows it by the name of the class only.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class AgentCommandAttribute : Attribute
    {
        public AgentCommandAttribute()
        {
        }

        public AgentCommandAttribute(string name)
        {
            Name = name;
        }

        public string Name { get; }

        public string Description { get; set; }
    }

    public enum ProbeItem
    {
        Sword,
        Shield
    }

    /// <summary>A plain class as an argument, with a rule of its own.</summary>
    public sealed class ProbeOrder
    {
        private int _size;

        public int Size
        {
            get => _size;
            set => _size = value >= 0 ? value : throw new ArgumentException("the size is below zero");
        }
    }

    /// <summary>A class that is no object of Unity: the bridge finds none of its objects.</summary>
    public sealed class PlainCommands
    {
        [AgentCommand("plainProbe")]
        public int OfObject()
        {
            return 1;
        }

        [AgentCommand("plainStaticProbe")]
        public static int OfClass()
        {
            return 2;
        }
    }

    /// <summary>An attribute whose description fails must not spoil the list.</summary>
    public static class BrokenCommands
    {
        [AttributeUsage(AttributeTargets.Method)]
        private sealed class AgentCommandAttribute : Attribute
        {
            public string Description => throw new InvalidOperationException("no description");
        }

        [AgentCommand]
        public static void BrokenDescriptionProbe()
        {
        }
    }

    /// <summary>A part of a game with commands of every kind.</summary>
    public class CommandProbe : MonoBehaviour
    {
        public int gold;

        public static int Resets;

        [AgentCommand("giveGold", Description = "Adds gold to the player.")]
        public int Give(int amount)
        {
            gold += amount;
            return gold;
        }

        [AgentCommand]
        public static void ResetProbe()
        {
            Resets++;
        }

        [AgentCommand("spawnProbeItem")]
        private string Spawn(ProbeItem item = ProbeItem.Shield, Vector3 at = default, int? count = 3, string label = null)
        {
            return $"{item} x{count} at {at.x},{at.y},{at.z} {label ?? "without a label"}";
        }

        [AgentCommand("equipProbe")]
        public static string Equip(GameObject on, ProbeOrder order = null, ProbeItem? item = ProbeItem.Shield, List<int> counts = null, int[] more = null)
        {
            return $"{(on == null ? "nobody" : on.name)} {item} size {order?.Size} counts {counts?.Count} more {more?.Length}";
        }

        [AgentCommand("failProbe")]
        public void Fail()
        {
            gold = -1;
            throw new InvalidOperationException("the chest is empty");
        }

        [AgentCommand("lazyFailProbe")]
        public IEnumerable<int> FailLater()
        {
            gold = -2;
            yield return 1;
            throw new InvalidOperationException("the list is broken");
        }

        [AgentCommand("vanishProbe")]
        public void Vanish()
        {
            DestroyImmediate(gameObject);
        }

        [AgentCommand("manyProbe")]
        public static int[] Many()
        {
            return new int[60];
        }

        [AgentCommand("longTextProbe")]
        public static string LongText()
        {
            return new string('x', 5000);
        }

        [AgentCommand("twiceProbe")]
        public void First()
        {
        }

        [AgentCommand("twiceProbe")]
        public void Second(int value)
        {
        }

        [AgentCommand("taskProbe")]
        public Task Later()
        {
            return Task.CompletedTask;
        }

        [AgentCommand("valueTaskProbe")]
        public ValueTask<int> LaterValue()
        {
            return new ValueTask<int>(1);
        }

        [AgentCommand("asyncVoidProbe")]
        public async void Forget()
        {
            await Task.Yield();
        }

        [AgentCommand("asyncSequenceProbe")]
        public async IAsyncEnumerable<int> Stream()
        {
            await Task.Yield();
            yield return 1;
        }

        [AgentCommand("refReturnProbe")]
        public ref int Place()
        {
            return ref gold;
        }

        [AgentCommand("coroutineProbe")]
        public IEnumerator Routine()
        {
            yield break;
        }

        [AgentCommand("outProbe")]
        public void Out(out int value)
        {
            value = 0;
        }

        [AgentCommand("refProbe")]
        public void Ref(ref int value)
        {
        }

        [AgentCommand("pointerProbe")]
        public unsafe void Pointer(int* value)
        {
        }

        [AgentCommand("genericProbe")]
        public void Generic<T>()
        {
        }

        public void NotMarkedProbe()
        {
        }
    }
}

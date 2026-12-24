#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;
using UnityEngine.AI;

namespace UnityAiBridge.Tools
{
    public sealed class NavPathResult
    {
        /// <summary>complete, partial, invalid, startOffMesh or endOffMesh.</summary>
        public string Status { get; set; } = "";

        public string AgentType { get; set; } = "";

        /// <summary>Length of the path in world units; 0 when there is none.</summary>
        public float Length { get; set; }

        /// <summary>The corners of the path in world space, at most 500 of them.</summary>
        public List<Vector3> Corners { get; set; } = new List<Vector3>();

        /// <summary>How many corners there are when not all of them are listed.</summary>
        public int? TotalCorners { get; set; }

        /// <summary>The place of the NavMesh nearest to 'from'; null when there is none near it.</summary>
        public Vector3? Start { get; set; }

        /// <summary>The place of the NavMesh nearest to 'to'; null when there is none near it.</summary>
        public Vector3? End { get; set; }

        /// <summary>From 'from' to 'start'.</summary>
        public float? StartDistance { get; set; }

        public float? EndDistance { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>The settings of a NavMeshAgent; what is left out stays as it is.</summary>
    public sealed class NavAgentValues
    {
        [ToolParam("Name of an agent type of the Navigation window, such as Humanoid.")]
        public string? AgentType { get; set; }

        [ToolParam("Greatest speed, units per second.")]
        public float? Speed { get; set; }

        [ToolParam("Turning speed, degrees per second.")]
        public float? AngularSpeed { get; set; }

        public float? Acceleration { get; set; }

        [ToolParam("The agent stops this far from its destination.")]
        public float? StoppingDistance { get; set; }

        public float? Radius { get; set; }

        public float? Height { get; set; }

        [ToolParam("How far the object is above the NavMesh, such as half of the height for a capsule with its pivot in the middle.")]
        public float? BaseOffset { get; set; }

        public bool? AutoBraking { get; set; }

        public bool? AutoRepath { get; set; }

        public bool? AutoTraverseOffMeshLink { get; set; }

        public ObstacleAvoidanceType? ObstacleAvoidance { get; set; }

        [ToolParam("From 0 (most important) to 99.")]
        public int? AvoidancePriority { get; set; }
    }

    public sealed class NavAgentResult
    {
        public ObjectRef GameObject { get; set; } = new ObjectRef();

        public string Component { get; set; } = "";

        public bool Added { get; set; }

        public NavAgentValues Values { get; set; } = new NavAgentValues();

        /// <summary>Whether there is a NavMesh of the agent type where the object is.</summary>
        public bool OnNavMesh { get; set; }

        public string? Note { get; set; }
    }

    /// <summary>Agent types of the project, shared with the bake tool of the optional assembly.</summary>
    internal static class NavAgentTypes
    {
        public static IEnumerable<int> Ids => Enumerable.Range(0, NavMesh.GetSettingsCount()).Select(i => NavMesh.GetSettingsByIndex(i).agentTypeID);

        public static string NameOf(int id)
        {
            var name = NavMesh.GetSettingsNameFromID(id);
            return string.IsNullOrEmpty(name) ? id.ToString() : name;
        }

        /// <param name="name">Null for the first type of the project, which is Humanoid unless it was renamed.</param>
        /// <exception cref="ToolException">There is no such agent type.</exception>
        public static int Find(string? name)
        {
            var ids = Ids.ToList();
            if (name == null)
            {
                return ids[0];
            }

            foreach (var id in ids)
            {
                if (string.Equals(NameOf(id), name.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"There is no agent type '{name}'.",
                $"Agent types of the project: {string.Join(", ", ids.Select(NameOf))}. New ones are made by the user in Window > AI > Navigation.");
        }
    }

    /// <summary>Paths over the NavMesh and the agents that walk on it. Baking needs the package com.unity.ai.navigation and is in its own assembly.</summary>
    public static class NavigationTools
    {
        private const string Category = "Navigation";
        private const int MaxCorners = 500;

        [BridgeTool(
            "find_nav_path",
            "Asks the NavMesh of the open scenes whether a place can be reached: gives the status, the length and the corners of the path. "
            + "status: complete (the end is reached), partial (the path ends at the place nearest to the end that can be reached), invalid, "
            + "startOffMesh or endOffMesh (no NavMesh close enough: more than two agent radii aside or one agent height above or below). Nothing is changed.",
            Category = Category, Access = AccessLevel.ReadOnly)]
        public static NavPathResult FindNavPath(
            ToolContext context,
            [ToolParam("World position {x, y, z}, or id or path of an object, whose position is taken.")] JToken from,
            [ToolParam("World position {x, y, z}, or id or path of an object.")] JToken to,
            [ToolParam("Name of the agent type. Default: the first one of the project (Humanoid).")] string? agentType = null)
        {
            var type = NavAgentTypes.Find(agentType);
            var source = Place(context, from, "from");
            var target = Place(context, to, "to");
            var settings = NavMesh.GetSettingsByID(type);
            var filter = new NavMeshQueryFilter { agentTypeID = type, areaMask = NavMesh.AllAreas };
            var result = new NavPathResult { AgentType = NavAgentTypes.NameOf(type) };

            var startOk = Snap(source, settings, filter, out var start, out var startDistance);
            var endOk = Snap(target, settings, filter, out var end, out var endDistance);
            result.Start = start;
            result.StartDistance = startDistance;
            result.End = end;
            result.EndDistance = endDistance;
            if (!startOk || !endOk)
            {
                result.Status = startOk ? "endOffMesh" : "startOffMesh";
                var nearest = startOk ? end : start;
                result.Note = nearest != null
                    ? $"The nearest place of the NavMesh is given as '{(startOk ? "end" : "start")}', but it is too far to count."
                    : $"There is no NavMesh for the agent type {result.AgentType} near that place. Bake it with bake_navmesh (needs the package com.unity.ai.navigation), or check the agent type.";
                return result;
            }

            var path = new NavMeshPath();
            if (!NavMesh.CalculatePath(start!.Value, end!.Value, filter, path) || path.status == NavMeshPathStatus.PathInvalid)
            {
                result.Status = "invalid";
                return result;
            }

            result.Status = path.status == NavMeshPathStatus.PathComplete ? "complete" : "partial";
            var corners = path.corners;
            for (var i = 1; i < corners.Length; i++)
            {
                result.Length += Vector3.Distance(corners[i - 1], corners[i]);
            }

            result.Corners = corners.Take(MaxCorners).ToList();
            result.TotalCorners = corners.Length > MaxCorners ? corners.Length : (int?)null;
            return result;
        }

        [BridgeTool(
            "set_nav_agent",
            "Adds a NavMeshAgent to an object, or changes the one it has. Only the values that are given are changed. "
            + "The agent moves only while the game runs, and only from a script that sets its destination.",
            Category = Category, SupportsDryRun = true)]
        public static NavAgentResult SetNavAgent(
            ToolContext context,
            [ToolParam("Id or path of the object.")] string target,
            [ToolParam("The settings of the agent. Default: add it with the defaults of Unity.")] NavAgentValues? values = null)
        {
            var go = SceneAccess.Editable(context, context.Objects.Resolve<GameObject>(target), target);
            values ??= new NavAgentValues();
            var type = values.AgentType != null ? NavAgentTypes.Find(values.AgentType) : (int?)null;
            RequireAtLeast(values.Speed, "speed", 0);
            RequireAtLeast(values.AngularSpeed, "angularSpeed", 0);
            RequireAtLeast(values.Acceleration, "acceleration", 0);
            RequireAtLeast(values.StoppingDistance, "stoppingDistance", 0);
            RequireAtLeast(values.Radius, "radius", 0.01f);
            RequireAtLeast(values.Height, "height", 0.01f);
            if (values.AvoidancePriority < 0 || values.AvoidancePriority > 99)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'avoidancePriority' must be from 0 to 99, got {values.AvoidancePriority}.");
            }

            var added = !go.TryGetComponent<NavMeshAgent>(out var agent);
            if (added)
            {
                agent = Undo.AddComponent<NavMeshAgent>(go);
                if (agent == null)
                {
                    throw new ToolException(ToolErrorCodes.ToolFailed, $"Unity did not add a NavMeshAgent to '{target}'.", "See get_console_logs.");
                }
            }
            else
            {
                Undo.RecordObject(agent, "Set NavMeshAgent");
            }

            if (type != null)
            {
                agent.agentTypeID = type.Value;
            }

            agent.speed = values.Speed ?? agent.speed;
            agent.angularSpeed = values.AngularSpeed ?? agent.angularSpeed;
            agent.acceleration = values.Acceleration ?? agent.acceleration;
            agent.stoppingDistance = values.StoppingDistance ?? agent.stoppingDistance;
            agent.radius = values.Radius ?? agent.radius;
            agent.height = values.Height ?? agent.height;
            agent.baseOffset = values.BaseOffset ?? agent.baseOffset;
            agent.autoBraking = values.AutoBraking ?? agent.autoBraking;
            agent.autoRepath = values.AutoRepath ?? agent.autoRepath;
            agent.autoTraverseOffMeshLink = values.AutoTraverseOffMeshLink ?? agent.autoTraverseOffMeshLink;
            agent.obstacleAvoidanceType = values.ObstacleAvoidance ?? agent.obstacleAvoidanceType;
            agent.avoidancePriority = values.AvoidancePriority ?? agent.avoidancePriority;
            SceneAccess.MarkDirty(go);

            var settings = NavMesh.GetSettingsByID(agent.agentTypeID);
            var filter = new NavMeshQueryFilter { agentTypeID = agent.agentTypeID, areaMask = NavMesh.AllAreas };
            var feet = go.transform.position - Vector3.up * agent.baseOffset;
            var onMesh = Snap(feet, settings, filter, out _, out _);
            return new NavAgentResult
            {
                GameObject = ComponentTools.RefOf(context, go),
                Component = context.Objects.GetId(agent),
                Added = added,
                Values = new NavAgentValues
                {
                    AgentType = NavAgentTypes.NameOf(agent.agentTypeID),
                    Speed = agent.speed,
                    AngularSpeed = agent.angularSpeed,
                    Acceleration = agent.acceleration,
                    StoppingDistance = agent.stoppingDistance,
                    Radius = agent.radius,
                    Height = agent.height,
                    BaseOffset = agent.baseOffset,
                    AutoBraking = agent.autoBraking,
                    AutoRepath = agent.autoRepath,
                    AutoTraverseOffMeshLink = agent.autoTraverseOffMeshLink,
                    ObstacleAvoidance = agent.obstacleAvoidanceType,
                    AvoidancePriority = agent.avoidancePriority
                },
                OnNavMesh = onMesh,
                Note = onMesh ? null : "There is no NavMesh of this agent type where the object is: the agent will not work there until it is baked."
            };
        }

        // The object may be above the ground (the pivot of a capsule), so the search goes further than what counts.
        private static bool Snap(Vector3 point, NavMeshBuildSettings settings, NavMeshQueryFilter filter, out Vector3? found, out float? distance)
        {
            var reach = Mathf.Max(4f, settings.agentHeight * 3f);
            if (!NavMesh.SamplePosition(point, out var hit, reach, filter))
            {
                found = null;
                distance = null;
                return false;
            }

            found = hit.position;
            var offset = hit.position - point;
            distance = offset.magnitude;
            return new Vector2(offset.x, offset.z).magnitude <= Mathf.Max(0.5f, settings.agentRadius * 2f)
                   && Mathf.Abs(offset.y) <= Mathf.Max(0.5f, settings.agentHeight);
        }

        private static Vector3 Place(ToolContext context, JToken token, string name)
        {
            if (token.Type == JTokenType.String)
            {
                return context.Objects.Resolve<GameObject>((string)token!).transform.position;
            }

            if (token is JObject point && point.Count == 3 && Number(point["x"]) is { } x && Number(point["y"]) is { } y && Number(point["z"]) is { } z)
            {
                return new Vector3(x, y, z);
            }

            throw new ToolException(
                ToolErrorCodes.InvalidArguments,
                $"'{name}' must be a position {{x, y, z}} or the id or path of an object.");
        }

        private static float? Number(JToken? token)
        {
            return token != null && (token.Type == JTokenType.Float || token.Type == JTokenType.Integer) ? (float)token : (float?)null;
        }

        private static void RequireAtLeast(float? value, string name, float least)
        {
            if (value is { } given && !(given >= least && !float.IsInfinity(given)))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'{name}' must be at least {least.ToString(System.Globalization.CultureInfo.InvariantCulture)}.");
            }
        }
    }
}

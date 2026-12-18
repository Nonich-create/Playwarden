using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Samples.CustomTool
{
    /// <summary>
    /// An example of a tool that a project adds for its agents. It only has to compile: the bridge finds it
    /// by the attribute, and neither the bridge nor the server changes.
    /// </summary>
    public static class ForestTool
    {
        private const int MaxTrees = 2000;

        // What the method returns is what the agent gets, as JSON.
        public sealed class Forest
        {
            public string Id { get; set; }

            public string Name { get; set; }

            public int Trees { get; set; }
        }

        [BridgeTool(
            "generate_forest",
            "Plants a forest of simple trees in a circle. On a terrain the trees stand on its surface.",
            Category = "Samples", Access = AccessLevel.SceneWrite)]
        public static Forest GenerateForest(
            ToolContext context,
            [ToolParam("How many trees to plant, up to 2000.")] int treeCount,
            [ToolParam("Radius of the forest in units.")] float radius,
            [ToolParam("The middle of the forest in world coordinates. Default: the origin.")] Vector3? center = null,
            [ToolParam("The same number gives the same forest.")] int seed = 1)
        {
            // Such an exception tells the agent what is wrong and what to do.
            if (treeCount < 1 || treeCount > MaxTrees)
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'treeCount' must be from 1 to {MaxTrees}, got {treeCount}.");
            }

            if (!(radius > 0))
            {
                throw new ToolException(ToolErrorCodes.InvalidArguments, $"'radius' must be positive, got {radius}.");
            }

            var random = new System.Random(seed);
            var forest = new GameObject("Forest");
            // Registered objects can be undone by the user and by the agent. The children belong to their root.
            Undo.RegisterCreatedObjectUndo(forest, "Generate Forest");
            forest.transform.position = center ?? Vector3.zero;
            for (var i = 0; i < treeCount; i++)
            {
                // The bridge reverts what is done so far.
                context.CancellationToken.ThrowIfCancellationRequested();
                var angle = (float)random.NextDouble() * Mathf.PI * 2;
                var distance = Mathf.Sqrt((float)random.NextDouble()) * radius;
                var position = forest.transform.position + new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle)) * distance;
                Plant(forest.transform, OnGround(position), 0.8f + (float)random.NextDouble() * 0.6f, i);
            }

            return new Forest { Id = context.Objects.GetId(forest), Name = forest.name, Trees = treeCount };
        }

        private static void Plant(Transform forest, Vector3 position, float size, int number)
        {
            var tree = new GameObject($"Tree {number}").transform;
            tree.SetParent(forest);
            tree.position = position;
            tree.localScale = Vector3.one * size;
            AddPart(tree, PrimitiveType.Cylinder, new Vector3(0, 1, 0), new Vector3(0.3f, 1, 0.3f));
            AddPart(tree, PrimitiveType.Sphere, new Vector3(0, 2.8f, 0), new Vector3(1.8f, 2.4f, 1.8f));
        }

        private static void AddPart(Transform tree, PrimitiveType type, Vector3 position, Vector3 scale)
        {
            var part = GameObject.CreatePrimitive(type).transform;
            part.SetParent(tree, false);
            part.localPosition = position;
            part.localScale = scale;
        }

        private static Vector3 OnGround(Vector3 position)
        {
            foreach (var terrain in Terrain.activeTerrains)
            {
                var place = position - terrain.transform.position;
                var size = terrain.terrainData.size;
                if (place.x >= 0 && place.z >= 0 && place.x <= size.x && place.z <= size.z)
                {
                    position.y = terrain.SampleHeight(position) + terrain.transform.position.y;
                    return position;
                }
            }

            return position;
        }
    }
}

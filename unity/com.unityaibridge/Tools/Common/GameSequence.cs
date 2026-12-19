#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;
using UnityEditor;
using UnityEngine;

namespace UnityAiBridge.Tools
{
    /// <summary>One frame of a sequence.</summary>
    internal sealed class SequenceTile
    {
        public SequenceTile(int frame, float gameTime, long elapsedMs, Color32[] pixels)
        {
            Frame = frame;
            GameTime = gameTime;
            ElapsedMs = elapsedMs;
            Pixels = pixels;
        }

        /// <summary>Time.frameCount.</summary>
        public int Frame { get; }

        /// <summary>The seconds of the game since the first frame of the sequence.</summary>
        public float GameTime { get; }

        /// <summary>The milliseconds of the clock since the first frame of the sequence.</summary>
        public long ElapsedMs { get; }

        /// <summary>The rows go from the bottom up.</summary>
        public Color32[] Pixels { get; }
    }

    /// <summary>
    /// Takes a number of pictures of the game at equal intervals, one per game frame at most, and puts them in a grid.
    /// The tool is polled only every 100 ms, so the pictures are taken by a check of <see cref="FrameWatcher"/>.
    /// Main thread only; nothing survives a reload of scripts.
    /// </summary>
    internal sealed class GameSequence
    {
        public const int MaxCount = 9;
        private const string Own = "sequence:";

        private static GameSequence? _current;

        private readonly ToolContext _context;
        private double _startedAt;
        private float _firstGameTime;
        private int _tileWidth;
        private int _tileHeight;

        private GameSequence(ToolContext context, int count, int intervalMs, int maxSize)
        {
            _context = context;
            Count = count;
            IntervalMs = intervalMs;
            MaxSize = maxSize;
        }

        public static GameSequence? Current => _current;

        public string Id => _context.RequestId;

        public int Count { get; }

        public int IntervalMs { get; }

        public int MaxSize { get; }

        public List<SequenceTile> Tiles { get; } = new List<SequenceTile>();

        public GameScreenshotSource Source { get; private set; }

        public string? CameraName { get; private set; }

        public string? Note { get; private set; }

        /// <summary>The check has stopped for a reason; the tool tells it to the agent.</summary>
        public ToolException? Failure { get; private set; }

        public bool Done => Tiles.Count >= Count;

        public int Columns => Layout(Tiles.Count).x;

        public int Rows => Layout(Tiles.Count).y;

        /// <summary>
        /// A grid that its owner fills with <see cref="Take"/>, at most <paramref name="count"/> pictures. It is not the
        /// <see cref="Current"/> one and does not stand in the way of it.
        /// </summary>
        public static GameSequence Detached(ToolContext context, int count, int maxSize)
        {
            return new GameSequence(context, count, 0, maxSize);
        }

        /// <exception cref="ToolException">Another sequence is going on.</exception>
        public static GameSequence Begin(ToolContext context, int count, int intervalMs, int maxSize)
        {
            if (_current != null && FrameWatcher.IsWatching(Own + _current.Id))
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"Another capture_sequence is still going on: {_current.Tiles.Count} of {_current.Count} frames are taken, request {_current.Id}.",
                    "Wait until it ends, or stop it with cancel_operation.");
            }

            var sequence = new GameSequence(context, count, intervalMs, maxSize);
            _current = sequence;
            FrameWatcher.Start(Own + sequence.Id, sequence.Check);
            ToolLog.Trace($"Sequence of {count} frames every {intervalMs} ms from frame {Time.frameCount}, request {sequence.Id}.");
            return sequence;
        }

        public static GameSequence? Find(string id)
        {
            return _current != null && _current.Id == id ? _current : null;
        }

        /// <summary>Forgets the sequence and stops its check.</summary>
        public static void End(GameSequence sequence, string reason)
        {
            FrameWatcher.Stop(Own + sequence.Id);
            if (_current == sequence)
            {
                _current = null;
            }

            ToolLog.Trace(
                $"Sequence ended with {sequence.Tiles.Count} of {sequence.Count} frames: {reason} Request {sequence.Id}.");
        }

        /// <summary>The columns and the rows of the grid. Wide before high: the picture of a game is wider than it is high.</summary>
        public static Vector2Int Layout(int count)
        {
            var columns = count <= 1 ? 1 : count <= 4 ? 2 : 3;
            return new Vector2Int(columns, (count + columns - 1) / columns);
        }

        /// <summary>The size of a frame, so that the whole grid is not longer than the limit on its longer side.</summary>
        public static Vector2Int TileSize(int count, int sourceWidth, int sourceHeight, int maxSize)
        {
            var layout = Layout(count);
            var scale = Mathf.Min(1f, Mathf.Min(maxSize / (float)layout.x / sourceWidth, maxSize / (float)layout.y / sourceHeight));
            return new Vector2Int(
                Mathf.Max(16, Mathf.FloorToInt(sourceWidth * scale)), Mathf.Max(16, Mathf.FloorToInt(sourceHeight * scale)));
        }

        public static string LabelOf(int index, SequenceTile tile)
        {
            return $"#{index} f{tile.Frame} t={tile.GameTime.ToString("F2", CultureInfo.InvariantCulture)}s";
        }

        /// <summary>The grid as a picture: the frames in reading order, each with its number, frame and time.</summary>
        public byte[] Compose(out Vector2Int size)
        {
            var tiles = new List<(Color32[] Pixels, string Label)>(Tiles.Count);
            for (var i = 0; i < Tiles.Count; i++)
            {
                tiles.Add((Tiles[i].Pixels, LabelOf(i + 1, Tiles[i])));
            }

            return ComposeGrid(tiles, _tileWidth, _tileHeight, out size);
        }

        /// <summary>The pictures in reading order, each with its label, as one PNG. The rows of the pixels go from the bottom up.</summary>
        public static byte[] ComposeGrid(IReadOnlyList<(Color32[] Pixels, string Label)> tiles, int tileWidth, int tileHeight, out Vector2Int size)
        {
            var layout = Layout(tiles.Count);
            size = new Vector2Int(layout.x * tileWidth, layout.y * tileHeight);
            var grid = new Texture2D(size.x, size.y, TextureFormat.RGB24, false);
            try
            {
                var background = new Color32[size.x * size.y];
                for (var i = 0; i < background.Length; i++)
                {
                    background[i] = new Color32(32, 32, 32, 255);
                }

                grid.SetPixels32(background);
                var scale = Mathf.Clamp(tileWidth / 256, 1, 4);
                for (var i = 0; i < tiles.Count; i++)
                {
                    var pixels = (Color32[])tiles[i].Pixels.Clone();
                    PixelFont.DrawLabel(pixels, tileWidth, tileHeight, tiles[i].Label, scale);
                    grid.SetPixels32((i % layout.x) * tileWidth, (layout.y - 1 - (i / layout.x)) * tileHeight, tileWidth, tileHeight, pixels);
                }

                grid.Apply();
                return grid.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(grid);
            }
        }

        [InitializeOnLoadMethod]
        private static void Subscribe()
        {
            EditorApplication.playModeStateChanged += change =>
            {
                // The sequence belongs to one game. With the domain kept, the next game would inherit it.
                if (change == PlayModeStateChange.ExitingEditMode || change == PlayModeStateChange.EnteredEditMode)
                {
                    _current = null;
                }
            };
        }

        /// <summary>Takes a picture of the game as it is now and puts it behind the others.</summary>
        /// <exception cref="ToolException">The game cannot be drawn.</exception>
        public void Take()
        {
            var now = Time.realtimeSinceStartupAsDouble;
            if (Tiles.Count == 0)
            {
                _startedAt = now;
                _firstGameTime = Time.time;
            }

            Tiles.Add(new SequenceTile(
                Time.frameCount, Time.time - _firstGameTime, (long)((now - _startedAt) * 1000), Grab()));
        }

        /// <summary>What the tools tell about the frames.</summary>
        public List<SequenceFrameInfo> Describe()
        {
            var frames = new List<SequenceFrameInfo>(Tiles.Count);
            for (var i = 0; i < Tiles.Count; i++)
            {
                var tile = Tiles[i];
                frames.Add(new SequenceFrameInfo { Index = i + 1, Frame = tile.Frame, GameTime = tile.GameTime, ElapsedMs = tile.ElapsedMs });
            }

            return frames;
        }

        // Once per frame of the running game. Must not throw.
        private WatchOutcome Check()
        {
            try
            {
                if (Tiles.Count > 0 && Time.realtimeSinceStartupAsDouble < _startedAt + (Tiles.Count * IntervalMs / 1000.0))
                {
                    return new WatchOutcome(false, new JValue(Tiles.Count), Time.frameCount);
                }

                Take();
            }
            catch (ToolException e)
            {
                Failure = e;
            }
            catch (Exception e)
            {
                ToolLog.Trace($"A frame of the sequence failed, request {Id}: {e.GetType().Name}: {ToolLog.Short(e.Message)}");
                Failure = new ToolException(ToolErrorCodes.ToolFailed, $"A frame of the sequence could not be taken: {e.Message}");
            }

            return new WatchOutcome(Done || Failure != null, new JValue(Tiles.Count), Time.frameCount);
        }

        private Color32[] Grab()
        {
            var first = Tiles.Count == 0;
            var texture = first || Source == GameScreenshotSource.GameView ? GameViewTextureOrNull() : null;
            if (texture == null && !first && Source == GameScreenshotSource.GameView)
            {
                throw new ToolException(
                    ToolErrorCodes.WrongEditorState,
                    $"The Game window went away while the sequence was taken. {Tiles.Count} of {Count} frames were taken.");
            }

            Camera? camera = null;
            if (first)
            {
                if (texture != null)
                {
                    Source = GameScreenshotSource.GameView;
                    var tile = TileSize(Count, texture.width, texture.height, MaxSize);
                    (_tileWidth, _tileHeight) = (tile.x, tile.y);
                    SceneRenderer.LogTexture(texture);
                    ToolLog.Trace($"Sequence frames come from the Game window, request {Id}.");
                }
                else
                {
                    camera = ScreenshotTools.FindCamera(_context, null);
                    Source = GameScreenshotSource.Camera;
                    CameraName = camera.name;
                    Note = GameShots.WhyNoGameViewTexture()
                           + " The frames are from the main camera, without the UI that is drawn over the screen.";
                    var full = SceneRenderer.Size(camera.aspect, MaxSize);
                    var tile = TileSize(Count, full.x, full.y, MaxSize);
                    (_tileWidth, _tileHeight) = (tile.x, tile.y);
                    ToolLog.Trace($"Sequence frames come from the camera '{camera.name}', request {Id}: {Note}");
                }
            }
            else if (Source == GameScreenshotSource.Camera)
            {
                camera = ScreenshotTools.FindCamera(_context, null);
            }

            var picture = texture != null
                ? SceneRenderer.CopyUpright(texture, _tileWidth, _tileHeight)
                : SceneRenderer.Capture(camera!, _tileWidth, _tileHeight);
            try
            {
                return picture.GetPixels32();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(picture);
            }
        }

        private static RenderTexture? GameViewTextureOrNull()
        {
            return GameShots.IgnoreGameViewTexture ? null : SceneRenderer.GameViewTexture();
        }
    }
}

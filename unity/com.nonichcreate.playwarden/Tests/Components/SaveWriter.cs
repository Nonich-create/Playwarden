using System.IO;
using System.Text;
using UnityEngine;

namespace Playwarden.Tests.Components
{
    /// <summary>A part of a game that saves a file when it starts.</summary>
    public class SaveWriter : MonoBehaviour
    {
        public string fileName;

        public string text;

        public bool Saved { get; private set; }

        private void Start()
        {
            File.WriteAllText(Path.Combine(Application.persistentDataPath, fileName), text, new UTF8Encoding(false));
            Saved = true;
        }
    }
}

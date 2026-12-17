// Tiny managed stand-in for the UnityEngine types the copied client data/service code mentions.
// Only Time.deltaTime is read at runtime (RServiceMatchmaking.Update); the rest are type references.
namespace UnityEngine
{
    public struct Color
    {
        public float r, g, b, a;
        public Color(float r, float g, float b, float a = 1f) { this.r = r; this.g = g; this.b = b; this.a = a; }
        public static Color white => new(1, 1, 1);
        public static Color red => new(1, 0, 0);
        public static Color green => new(0, 1, 0);
    }
    public struct Resolution { public int width; public int height; public int refreshRate; }
    public class Object { public string name = string.Empty; }
    public class GameObject : Object { }
    public class Texture : Object { }
    public class Texture2D : Texture { }
    public enum KeyCode { None = 0 }
    public static class Time
    {
        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        private static double _last;
        // Called once per pumped frame.
        public static void Tick() { double now = Clock.Elapsed.TotalSeconds; deltaTime = (float)(now - _last); _last = now; }
        public static float deltaTime { get; private set; }
        public static float time => (float)Clock.Elapsed.TotalSeconds;
        public static float realtimeSinceStartup => time;
    }
    public static class Resources
    {
        public static T Load<T>(string path) where T : Object => null;
        public static Object Load(string path) => null;
    }
    public static class Mathf { public static int FloorToInt(float f) => (int)System.Math.Floor(f); public static int CeilToInt(float f) => (int)System.Math.Ceiling(f); }
    public static class Debug { public static bool isDebugBuild => false; }
    public static class Application { public static string dataPath => TestEnv.ClientDataPath; }
}

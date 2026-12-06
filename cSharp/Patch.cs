using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Doorstop
{
    public static class Entrypoint
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate IntPtr GetPathDelegate();

        [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
        static extern void mono_add_internal_call([MarshalAs(UnmanagedType.LPStr)] string name, IntPtr method);

        [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr mono_string_from_utf16([MarshalAs(UnmanagedType.LPWStr)] string text);

        [DllImport("mono-2.0-bdwgc", CallingConvention = CallingConvention.Cdecl)]
        static extern uint mono_gchandle_new(IntPtr obj, bool pinned);

        static GetPathDelegate getPath; //Static so the delegate is never garbage collected
        static IntPtr monoString; //MonoString kept alive by a pinned gc handle
        static string root;
        static string modDir;

        public static void Start()
        {
            root = Environment.GetEnvironmentVariable("UNITY_DATA_OVERRIDE");
            if (string.IsNullOrEmpty(root)) return; //Normal launch through the exe

            AppDomain.CurrentDomain.AssemblyLoad += (sender, args) =>
            {
                if (args.LoadedAssembly.GetName().Name != "Assembly-CSharp") return;
                try
                {
                    Directory.CreateDirectory(root);
                    Redirect(root.Replace('\\', '/'));
                }
                catch (Exception e)
                {
                    LogLater("Failed to override persistentDataPath, using the default path.\n" + e, true);
                }

                var t = new Thread(() =>
                {
                    Thread.Sleep(100); //Ensure unity is properly loaded
                    SceneManager.sceneLoaded += OnFirstScene;
                });
                t.IsBackground = true;
                t.Start();
            };
        }

        static void OnFirstScene(Scene scene, LoadSceneMode mode)
        {
            SceneManager.sceneLoaded -= OnFirstScene;
            LoadMods();
        }

        static void Redirect(string path)
        {
            monoString = mono_string_from_utf16(path);
            mono_gchandle_new(monoString, true); //Keep it alive and unmoved
            getPath = () => monoString;
            var fn = Marshal.GetFunctionPointerForDelegate(getPath);

            //Register the names unity uses
            mono_add_internal_call("UnityEngine.Application::get_persistentDataPath", fn);
            mono_add_internal_call("UnityEngine.Application::get_persistentDataPath()", fn);
        }

        static void LoadMods()
        {
            modDir = Path.Combine(Directory.GetCurrentDirectory(), "mods");

            string LauncherDump = "\n\n\n====================================\nWarning this version has been launched through SonicRaptor's launcher.\nThis may potentially lead to crashes.\n";
            if (!Directory.Exists(modDir))
            {
                LauncherDump += "\n No mods loaded";
            }
            else
            {
                List<string> modFiles = Directory.GetFiles(modDir, "*.dll").ToList();
                List<Type> mods = new List<Type>();
                foreach (string mod in modFiles) //Validate each mod file
                {
                    try
                    {
                        Assembly assembly = Assembly.LoadFrom(mod);
                        var namespaces = assembly.GetTypes().Select(t => t.Namespace).Distinct();
                        foreach (var ns in namespaces) //Idk what datatype this is so hopefully var works
                        {
                            Type init = assembly.GetType(ns + ".Init"); //Get the Init Struct
                            if (init != null)
                            {
                                mods.Add(init);
                            }
                            //Add version validation here later
                        }
                    }
                    catch {} //Send the error to the shadow realm
                }
                Dictionary<string, Type> modMap = mods.ToDictionary(m => m.Namespace, m => m); //Start setting up a Khans topographical sort
                Dictionary<string, int> inDegree = mods.ToDictionary(m => m.Namespace, m=> 0);
                Dictionary<string, List<string>> adjList = mods.ToDictionary(m => m.Namespace, m => new List<string>());
                for (int i = mods.Count - 1; i >= 0; i--) //Validate each dependency
                {
                    Type mod = mods[i];
                    FieldInfo dependencyField = mod.GetField("Dependencies");
                    string[] dependencies = dependencyField?.GetValue(null) as string[];

                    if (dependencies != null && dependencies.Length > 0)
                    {
                        foreach (string dependency in dependencies)
                        {
                            bool isPresent = mods.Any(loadedMod => loadedMod.Namespace == dependency);
                            if (!isPresent)
                            {
                                LogLater($"!!! Mod {mod.Namespace} is missing required dependency {dependency} !!!", true);
                                mods.Remove(mod); //Do not load the mod if its missing components
                                modMap.Remove(mod.Namespace);
                                inDegree.Remove(mod.Namespace);
                                adjList.Remove(mod.Namespace);
                                break;
                            }
                            if (modMap.ContainsKey(dependency)) //Setup a Khans topographical sort
                            {
                                adjList[dependency].Add(mod.Namespace);
                                inDegree[mod.Namespace]++;
                            }
                        }
                    }
                }
                List<string> queue = new List<string>(inDegree.Where(d => d.Value == 0).Select(d => d.Key)); //Start the queue by selecting the namespaces of all mods with 0 dependencies
                List<Type> sortedMods = new List<Type>();
                while (queue.Count > 0)
                {
                    string currentNamespace = queue[0]; //Get the first element in the queue
                    queue.RemoveAt(0);
                    sortedMods.Add(modMap[currentNamespace]); //Add the struct instead of the namespace
                    foreach (string dependentNamespaces in adjList[currentNamespace])
                    {
                        inDegree[dependentNamespaces]--;
                        if (inDegree[dependentNamespaces] == 0)
                        {
                            queue.Add(dependentNamespaces);
                        }
                    }
                }
                if (sortedMods.Count != mods.Count) //If theres a circular import causing less mods in the sorted mods list compared to the total valid mods list
                {
                    foreach (string modNamespace in inDegree.Where(d => d.Value > 0).Select(d => d.Key))
                    {
                        LogLater($"!!! Mod {modNamespace} has a circular import !!!", true);
                    }
                }
                LauncherDump += "\n Mods loaded:";
                foreach (Type mod in sortedMods)
                {
                    LauncherDump += $"\n - {mod.Namespace} v{mod.Assembly.GetName().Version}";
                    try
                    {
                        FieldInfo field = mod.GetField("OnStart");
                        Action onStart = field?.GetValue(null) as Action;
                        onStart?.Invoke(); //Calls each OnStart method
                    }
                    catch (Exception e)
                    {
                        LogLater($"!!! Mod {mod.Namespace} failed in OnStart !!!\n{e}", true);
                    }
                }
            }
            LauncherDump += "\n====================================\n\n\n\n";

            LogLater(LauncherDump, false);
        }

        static void LogLater(string message, bool isError)
        {
            var thread = new Thread(() =>
            {
                Thread.Sleep(100);
                if (isError)
                {
                    Debug.LogError(message);
                }
                else {
                    Debug.LogWarning(message);
                }
            });
            thread.IsBackground = true;
            thread.Start();
        }
        
        static Assembly ResolveFromMods(object sender, ResolveEventArgs args) //Fallback to ensure the mods get found despite being in a seperate folder
        {
            string name = new AssemblyName(args.Name).Name;
            string path = Path.Combine(modDir, name + ".dll");
            if (File.Exists(path)) return Assembly.LoadFrom(path);
            else return null;
        }
    }
}
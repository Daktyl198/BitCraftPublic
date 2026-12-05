using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
#if GPU_INSTANCER
using GPUInstancer;
#endif
using Object = UnityEngine.Object;

namespace BitCraft.Tools
{
    /// <summary>
    /// Draws the instanced hex terrain (columns, side and top decorations). Prototypes are identified by
    /// their prefab GameObject; each has a matrix array owned by <see cref="HexTileTerrainBuilder"/>.
    /// Uses GPU Instancer when it is installed and a scene manager is available, otherwise falls back to
    /// Unity's built-in Graphics.RenderMeshInstanced.
    /// </summary>
    public abstract class TerrainInstanceRenderer
    {
        private static readonly Dictionary<Material, Material> InstancedMaterialBySource = new();
        private static string _cachedRendererArg;
        private static bool _hasParsedRendererArg;

        /// <summary>Current floating-origin offset reported by <see cref="SetDistanceDensityOrigin"/>.</summary>
        public static Vector3 DistanceDensityOriginOffset { get; private set; }

        public static TerrainInstanceRenderer Create(Object gpuInstancerPrefabManager)
        {
#if GPU_INSTANCER
            if (gpuInstancerPrefabManager is GPUInstancerPrefabManager manager && manager != null)
            {
                return new GpuInstancerTerrainRenderer(manager);
            }
#endif
            if (!Application.isPlaying)
            {
                return new BuiltinTerrainInstanceRenderer();
            }

            if (string.Equals(GetRendererCommandLineArg(), "builtin", StringComparison.OrdinalIgnoreCase))
            {
                return new BuiltinTerrainInstanceRenderer();
            }

            return new CellTerrainInstanceRenderer();
        }

        private static string GetRendererCommandLineArg()
        {
            if (_hasParsedRendererArg)
            {
                return _cachedRendererArg;
            }

            _hasParsedRendererArg = true;
            const string prefix = "-terrainRenderer=";
            var args = Environment.GetCommandLineArgs();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    _cachedRendererArg = arg.Substring(prefix.Length);
                    break;
                }
            }

            return _cachedRendererArg;
        }

        /// <summary>Floating origin offset that distance-density thinning measures from.</summary>
        public static void SetDistanceDensityOrigin(Vector3 offset)
        {
            DistanceDensityOriginOffset = offset;
#if GPU_INSTANCER
            GPUInstancerAPI.DistanceDensityOriginOffset = offset;
#endif
        }

        internal static bool IsActiveBelowRoot(Transform t, Transform root)
        {
            for (; t != null && t != root; t = t.parent)
            {
                if (!t.gameObject.activeSelf)
                {
                    return false;
                }
            }

            return true;
        }

        internal static Material GetInstancedMaterial(Material source)
        {
            if (source == null)
            {
                return null;
            }

            if (source.enableInstancing)
            {
                return source;
            }

            if (!InstancedMaterialBySource.TryGetValue(source, out var instanced) || instanced == null)
            {
                instanced = new Material(source) { name = source.name + " (Instanced)", enableInstancing = true };
                InstancedMaterialBySource[source] = instanced;
            }

            return instanced;
        }

        /// <summary>Whether this prefab can be drawn by this renderer.</summary>
        public abstract bool IsValidPrototype(GameObject prefab);

        /// <summary>Registers a runtime copy of <paramref name="original"/> as a new prototype and returns the copy's object, which the caller may modify before first use.</summary>
        public abstract GameObject ClonePrototype(GameObject original);

        /// <summary>Called when the matrix array was (re)allocated.</summary>
        public abstract void Initialize(GameObject prefab, Matrix4x4[] matrices);

        /// <summary>Called when entries of an already initialized matrix array changed.</summary>
        public abstract void UpdateMatrices(GameObject prefab, Matrix4x4[] matrices);

        /// <summary>Called when only <paramref name="count"/> entries starting at <paramref name="start"/> changed.</summary>
        public virtual void UpdateMatrices(GameObject prefab, Matrix4x4[] matrices, int start, int count) => UpdateMatrices(prefab, matrices);

        /// <summary>Only the first <paramref name="usedLength"/> entries of the prototype's matrix array can be occupied.</summary>
        public virtual void SetUsedLength(GameObject prefab, int usedLength) { }

        /// <summary>Notifies the renderer that the builder shifted all existing matrices by <paramref name="offset"/> in XZ.</summary>
        public virtual void AddFloatingOriginOffset(Vector3 offset) { }

        /// <summary>Thins instances with distance from the camera (x, y: near range, z, w: far range), keeping <paramref name="farFraction"/> of them far away.</summary>
        public virtual void SetDistanceDensity(GameObject prefab, Vector4 parameters, float farFraction) { }

        public abstract void Release(GameObject prefab);

        /// <summary>Unregisters a prototype created with <see cref="ClonePrototype"/>. The caller destroys the returned object.</summary>
        public virtual void RemovePrototype(GameObject prefab) => Release(prefab);

        public virtual void StartEditorSimulation() { }
        public virtual void StopEditorSimulation() { }
    }

#if GPU_INSTANCER
    public sealed class GpuInstancerTerrainRenderer : TerrainInstanceRenderer
    {
        private readonly GPUInstancerPrefabManager _manager;
        private readonly Dictionary<GameObject, GPUInstancerPrefabPrototype> _prototypeByPrefab = new();

        public GpuInstancerTerrainRenderer(GPUInstancerPrefabManager manager)
        {
            _manager = manager;
        }

        private GPUInstancerPrefabPrototype GetPrototype(GameObject prefab)
        {
            if (prefab == null)
            {
                return null;
            }

            if (!_prototypeByPrefab.TryGetValue(prefab, out var prototype))
            {
                var gpuiPrefab = prefab.GetComponent<GPUInstancerPrefab>();
                prototype = gpuiPrefab != null ? gpuiPrefab.prefabPrototype : null;
                _prototypeByPrefab.Add(prefab, prototype);
            }

            return prototype;
        }

        public override bool IsValidPrototype(GameObject prefab) => GetPrototype(prefab) != null;

        public override GameObject ClonePrototype(GameObject original)
        {
            var copy = GPUInstancerAPI.ClonePrototypeAtRuntime(_manager, GetPrototype(original));
            copy.prefabObject = Object.Instantiate(copy.prefabObject);
            _prototypeByPrefab[copy.prefabObject] = copy;
            return copy.prefabObject;
        }

        public override void Initialize(GameObject prefab, Matrix4x4[] matrices)
        {
            GPUInstancerAPI.InitializeWithMatrix4x4Array(_manager, GetPrototype(prefab), matrices);
        }

        public override void UpdateMatrices(GameObject prefab, Matrix4x4[] matrices)
        {
            GPUInstancerAPI.UpdateVisibilityBufferWithMatrix4x4Array(_manager, GetPrototype(prefab), matrices);
        }

        public override void UpdateMatrices(GameObject prefab, Matrix4x4[] matrices, int start, int count)
        {
            GPUInstancerAPI.UpdateVisibilityBufferWithMatrix4x4Array(_manager, GetPrototype(prefab), matrices, start, start, count);
        }

        public override void SetDistanceDensity(GameObject prefab, Vector4 parameters, float farFraction)
        {
            var prototype = GetPrototype(prefab);
            prototype.distanceDensityParameters = parameters;
            prototype.distanceDensityFarFraction = farFraction;
        }

        public override void Release(GameObject prefab)
        {
            GPUInstancerAPI.ReleaseInstanceBuffers(_manager, GetPrototype(prefab));
            _prototypeByPrefab.Remove(prefab);
        }

        public override void RemovePrototype(GameObject prefab)
        {
            var prototype = GetPrototype(prefab);
            _prototypeByPrefab.Remove(prefab);
            if (prototype == null)
            {
                return;
            }

            if (_manager != null)
            {
                GPUInstancerAPI.RemovePrototypeAtRuntime(_manager, prototype);
            }

            Object.Destroy(prototype);
        }

#if UNITY_EDITOR
        public override void StartEditorSimulation() => GPUInstancerAPI.StartEditorSimulation(_manager);
        public override void StopEditorSimulation() => GPUInstancerAPI.StopEditorSimulation(_manager);
#endif
    }
#endif

    /// <summary>
    /// Fallback used when GPU Instancer is not installed: draws every prototype's LOD0 meshes each frame
    /// with Graphics.RenderMeshInstanced. No GPU culling or LODs, so it costs more frame time than GPU
    /// Instancer, but the terrain renders correctly.
    /// </summary>
    public sealed class BuiltinTerrainInstanceRenderer : TerrainInstanceRenderer
    {
        private const int MaxInstancesPerCall = 1023;

        private sealed class DrawItem
        {
            public Mesh Mesh;
            public int SubMesh;
            public RenderParams Params;
            public Matrix4x4 Local;
            public bool IsIdentity;
            public Matrix4x4[] Combined;
        }

        private sealed class Prototype
        {
            public readonly List<DrawItem> Items = new();
            public Matrix4x4[] Matrices;
            public int UsedLength = int.MaxValue;
        }

        private static readonly Bounds WorldBounds = new(Vector3.zero, Vector3.one * 1_000_000f);

        private readonly Dictionary<GameObject, Prototype> _prototypes = new();
        private readonly Dictionary<GameObject, int> _pendingUsedLength = new();
        private Driver _driver;

        public override bool IsValidPrototype(GameObject prefab) =>
            prefab != null && prefab.GetComponentInChildren<MeshFilter>(true) != null;

        public override GameObject ClonePrototype(GameObject original) => Object.Instantiate(original);

        public override void Initialize(GameObject prefab, Matrix4x4[] matrices)
        {
            if (prefab == null)
            {
                return;
            }

            if (!_prototypes.TryGetValue(prefab, out var prototype))
            {
                prototype = BuildPrototype(prefab);
                if (_pendingUsedLength.Remove(prefab, out var usedLength))
                {
                    prototype.UsedLength = usedLength;
                }

                _prototypes.Add(prefab, prototype);
            }

            prototype.Matrices = matrices;
            Recombine(prototype);
            EnsureDriver();
        }

        public override void SetUsedLength(GameObject prefab, int usedLength)
        {
            if (prefab == null)
            {
                return;
            }

            if (_prototypes.TryGetValue(prefab, out var prototype))
            {
                prototype.UsedLength = usedLength;
            }
            else
            {
                _pendingUsedLength[prefab] = usedLength;
            }
        }

        public override void UpdateMatrices(GameObject prefab, Matrix4x4[] matrices)
        {
            if (prefab != null && _prototypes.TryGetValue(prefab, out var prototype))
            {
                prototype.Matrices = matrices;
                Recombine(prototype);
            }
            else
            {
                Initialize(prefab, matrices);
            }
        }

        public override void UpdateMatrices(GameObject prefab, Matrix4x4[] matrices, int start, int count)
        {
            if (prefab == null || !_prototypes.TryGetValue(prefab, out var prototype) || prototype.Matrices != matrices)
            {
                UpdateMatrices(prefab, matrices);
                return;
            }

            RecombineRange(prototype, start, count);
        }

        public override void Release(GameObject prefab)
        {
            if (prefab != null)
            {
                _prototypes.Remove(prefab);
                _pendingUsedLength.Remove(prefab);
            }
        }

        private static Prototype BuildPrototype(GameObject prefab)
        {
            var prototype = new Prototype();
            var root = prefab.transform;

            IEnumerable<Renderer> renderers;
            var lodGroup = prefab.GetComponentInChildren<LODGroup>(true);
            if (lodGroup != null && lodGroup.lodCount > 0)
            {
                renderers = lodGroup.GetLODs()[0].renderers;
            }
            else
            {
                renderers = prefab.GetComponentsInChildren<MeshRenderer>(true);
            }

            foreach (var renderer in renderers)
            {
                if (renderer == null || !renderer.enabled || !IsActiveBelowRoot(renderer.transform, root))
                {
                    continue;
                }

                var filter = renderer.GetComponent<MeshFilter>();
                var mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null)
                {
                    continue;
                }

                var local = root.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                var materials = renderer.sharedMaterials;
                for (var subMesh = 0; subMesh < mesh.subMeshCount && subMesh < materials.Length; subMesh++)
                {
                    var material = GetInstancedMaterial(materials[subMesh]);
                    if (material == null)
                    {
                        continue;
                    }

                    prototype.Items.Add(new DrawItem
                    {
                        Mesh = mesh,
                        SubMesh = subMesh,
                        Local = local,
                        IsIdentity = local.isIdentity,
                        Params = new RenderParams(material)
                        {
                            worldBounds = WorldBounds,
                            shadowCastingMode = renderer.shadowCastingMode,
                            receiveShadows = renderer.receiveShadows,
                            layer = renderer.gameObject.layer,
                        },
                    });
                }
            }

            return prototype;
        }

        private static void Recombine(Prototype prototype)
        {
            var source = prototype.Matrices;
            if (source == null)
            {
                return;
            }

            foreach (var item in prototype.Items)
            {
                if (item.IsIdentity)
                {
                    item.Combined = source;
                    continue;
                }

                if (item.Combined == null || item.Combined.Length != source.Length || item.Combined == source)
                {
                    item.Combined = new Matrix4x4[source.Length];
                }

                for (var i = 0; i < source.Length; i++)
                {
                    item.Combined[i] = source[i] * item.Local;
                }
            }
        }

        private static void RecombineRange(Prototype prototype, int start, int count)
        {
            var source = prototype.Matrices;
            if (source == null || count <= 0)
            {
                return;
            }

            var end = Mathf.Min(start + count, source.Length);
            foreach (var item in prototype.Items)
            {
                if (item.IsIdentity)
                {
                    continue;
                }

                for (var i = start; i < end; i++)
                {
                    item.Combined[i] = source[i] * item.Local;
                }
            }
        }

        private void Draw()
        {
            foreach (var prototype in _prototypes.Values)
            {
                if (prototype.Matrices == null)
                {
                    continue;
                }

                foreach (var item in prototype.Items)
                {
                    var matrices = item.Combined;
                    var length = Mathf.Min(prototype.UsedLength, matrices.Length);
                    for (var start = 0; start < length; start += MaxInstancesPerCall)
                    {
                        var count = Mathf.Min(MaxInstancesPerCall, length - start);
                        Graphics.RenderMeshInstanced(item.Params, item.Mesh, item.SubMesh, matrices, count, start);
                    }
                }
            }
        }

        private void EnsureDriver()
        {
            if (_driver != null || !Application.isPlaying)
            {
                return;
            }

            var go = new GameObject(nameof(BuiltinTerrainInstanceRenderer)) { hideFlags = HideFlags.DontSave };
            _driver = go.AddComponent<Driver>();
            _driver.Owner = this;
        }

        private sealed class Driver : MonoBehaviour
        {
            public BuiltinTerrainInstanceRenderer Owner;

            private void LateUpdate() => Owner?.Draw();
        }
    }
}

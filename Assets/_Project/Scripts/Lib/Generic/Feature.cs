using System.Collections.Generic;
using BitCraft;
using BitCraft.Tools;
using BitCraft.VFX;
using UnityEngine;
using Object = UnityEngine.Object;
using System.Collections;
using BitCraft.IconsTool;
using System.Linq;

public class Feature : IOutline
{
    public bool HasModelInstance => _model != null;
    public bool IsGpuInstanced => ResourceInstanceRenderer.IsHandleLive(_instanceHandle);

    public FeatureEntity FeatureEntity
    {
        get
        {
            if (_model == null)
            {
                PromoteImplicitly();
            }

            return _featureEntity;
        }

        private set => _featureEntity = value;
    }

    private BitCraft.VFX.ParticleCategory _particleCategory;

    /// <summary>Which "Disable Particles" setting hides this feature's ambient particles. Set before SetPrefab.</summary>
    public BitCraft.VFX.ParticleCategory ParticleCategory
    {
        get => _particleCategory;
        set
        {
            _particleCategory = value;
            TagParticleCategory();
        }
    }

    private void TagParticleCategory()
    {
        // Most models have no particles; skipping them keeps thousands of resources from each getting a component.
        if (_model != null && BitCraft.VFX.ParticleCategoryGroup.PrefabHasEffects(ModelPrefab))
        {
            BitCraft.VFX.ParticleCategoryGroup.Tag(_model, _particleCategory);
        }
    }

    public GameObject Model
    {
        get
        {
            if (_model == null)
            {
                PromoteImplicitly();
            }

            return _model;
        }
    }

    /// <summary>
    /// Explicitly promotes an instanced feature into a pooled GameObject (e.g., on harvest hit or depletion).
    /// Removes the GPU instance slot first and synchronously initializes any VFXSource behaviours on the model.
    /// </summary>
    public GameObject EnsureModel()
    {
        if (_model != null)
        {
            return _model;
        }

        var wasInstanced = _instanceHandle.IsValid;
        if (wasInstanced)
        {
            ResourceInstanceRenderer.Remove(ref _instanceHandle);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            ResourceInstanceRenderer.RecordExplicitPromotion();
#endif
        }

        CreateModelInstance();

        if (wasInstanced && _model != null && PrefabHasVfxSource())
        {
            var vfxSources = _model.GetComponentsInChildren<VFXSource>(true);
            for (var i = 0; i < vfxSources.Length; i++)
            {
                if (vfxSources[i] != null && vfxSources[i].enabled)
                {
                    vfxSources[i].EnsureInitialized();
                }
            }
        }

        return _model;
    }

    public bool PrefabHasVfxSource()
    {
        if (ModelPrefab == null)
        {
            return false;
        }

        if (!PrefabHasVfxSourceCache.TryGetValue(ModelPrefab, out var hasVfx))
        {
            hasVfx = ModelPrefab.GetComponentInChildren<VFXSource>(true) != null;
            PrefabHasVfxSourceCache[ModelPrefab] = hasVfx;
        }

        return hasVfx;
    }

    private void PromoteImplicitly()
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (_instanceHandle.IsValid)
        {
            ResourceInstanceRenderer.RecordAccidentalPromotion(ModelPrefab != null ? ModelPrefab.name : "<null>");
        }
#endif
        EnsureModel();
    }

    public CombatCanvas CombatCanvas
    {
        get
        {
            CreateRootInstance();
            if (_combatCanvas == null)
            {
                _combatCanvas = FeatureManager.GetCombatCanvas(_root.transform);
            }

            return _combatCanvas;
        }

        private set => _combatCanvas = value;
    }

    public Canvas Canvas
    {
        get
        {
            CreateRootInstance();
            if (_canvas == null)
            {
                _canvas = FeatureManager.GetCanvas(_root.transform);
            }

            return _canvas;
        }

        private set => _canvas = value;
    }

    public TextMesh Label
    {
        get
        {
            CreateRootInstance();
            if (_label == null)
            {
                _label = FeatureManager.GetLabel(_root.transform);
            }

            return _label;
        }

        private set => _label = value;
    }

    public GameObject FootprintNode
    {
        get;
        set;
    } = null;

    public GameObject ModelPrefab
    {
        get;
        private set;
    }

    public ulong EntityId
    {
        get;
        set;
    }

    public float LastHealth
    {
        get;
        set;
    }

    private GameObject _model;
    private FeatureEntity _featureEntity;
    private CombatCanvas _combatCanvas;
    private Canvas _canvas;
    private TextMesh _label;
    private Vector3 _originalScale;
    private Renderer[] _renderers;

    // The root object for the hierarchy, this holds all renderers, colliders, etc. for the entire feature. The
    // root is only created if there is something that requires GameObjects to be present in the scene.
    private GameObject _root;

    // Transformations for building the local transform, these only matter if
    // there is no root.
    private readonly LightweightTransform _rootTransform;
    private readonly LightweightTransform _modelTransform;
    private List<Collider> _instancedColliders;
    private ResourceInstanceRenderer.InstanceHandle _instanceHandle;

    private bool _isDespawning;

    public bool OutlineRendersThroughGeometry => _isWaterFeature; // Fish should ignore depth-testing with water.
    private bool _isWaterFeature;

    public Feature()
    {
        _rootTransform = LightweightTransform.Get();
        _modelTransform = LightweightTransform.Get();
        _modelTransform.SetParent(_rootTransform);
    }

    public void SetPrefab(Vector3 rootPosition, GameObject prefab, bool gpuInstance, bool spawnColliders)
    {
        SetRootPosition(rootPosition);
        ModelPrefab = prefab;

        // Apply random scale from the prefab to _modelTransform so instanced and promoted models match identically.
        var randomizer = GetPrefabRandomizerScale(ModelPrefab);
        if (randomizer != null)
        {
            randomizer.ApplyRandom(rootPosition, _modelTransform);
        }

        if (gpuInstance && ResourceInstanceRenderer.IsEligible(ModelPrefab))
        {
            _instanceHandle = ResourceInstanceRenderer.Add(ModelPrefab, GetModelTransform());
            if (_instanceHandle.IsValid)
            {
                if (spawnColliders)
                {
                    SpawnColliders();
                }

                return;
            }
        }

        CreateModelInstance();

        if (_model != null)
        {
            foreach (var waterLevel in _model.GetComponentsInChildren<PlaceAtWaterLevel>())
            {
                waterLevel.Apply(this);
                _isWaterFeature = true;
            }
        }
    }

    void SpawnColliders()
    {
        if (ModelPrefab == null)
        {
            return;
        }

        var colliders = ModelPrefab.GetComponentsInChildren<Collider>(true);
        if (colliders == null || colliders.Length == 0)
        {
            return;
        }

        var prefabRoot = ModelPrefab.transform;
        var rootWorldToLocal = prefabRoot.worldToLocalMatrix;
        var modelMatrix = Matrix4x4.TRS(
            _modelTransform.localPosition,
            _modelTransform.localRotation * prefabRoot.localRotation,
            Vector3.Scale(_modelTransform.localScale, prefabRoot.localScale));

        for (var i = 0; i < colliders.Length; i++)
        {
            var src = colliders[i];
            if (src == null || !src.enabled || src.isTrigger || !TerrainInstanceRenderer.IsActiveBelowRoot(src.transform, prefabRoot))
            {
                continue;
            }

            // Skip [Gg]rass colliders (matches original behavior).
            var checkTransform = src.transform.parent;
            var grass = false;
            while (checkTransform != null)
            {
                if (checkTransform.name.Contains("rass"))
                {
                    grass = true;
                    break;
                }

                checkTransform = checkTransform.parent;
            }

            if (grass)
            {
                continue;
            }

            if (!(src is CapsuleCollider || src is BoxCollider || src is SphereCollider || src is MeshCollider))
            {
                continue;
            }

            CreateRootInstance();

            if (_instancedColliders == null)
            {
                _instancedColliders = new List<Collider>(colliders.Length);
            }

            var relMatrix = modelMatrix * rootWorldToLocal * src.transform.localToWorldMatrix;
            var newColliderGo = new GameObject("ProxyCollider");
            newColliderGo.transform.SetParent(_root.transform, false);
            if (relMatrix.ValidTRS())
            {
                newColliderGo.transform.localPosition = relMatrix.GetColumn(3);
                newColliderGo.transform.localRotation = relMatrix.rotation;
                newColliderGo.transform.localScale = relMatrix.lossyScale;
            }
            else
            {
                newColliderGo.transform.localPosition = src.transform.localPosition;
                newColliderGo.transform.localRotation = src.transform.localRotation;
                newColliderGo.transform.localScale = Vector3.Scale(_modelTransform.localScale, src.transform.localScale);
            }
            newColliderGo.layer = src.gameObject.layer;
            var proxyEntity = newColliderGo.AddComponent<FeatureProxyEntity>();
            proxyEntity.EntityId = EntityId;

            Collider copy = null;
            if (src is CapsuleCollider cap)
            {
                var c = newColliderGo.AddComponent<CapsuleCollider>();
                c.center = cap.center;
                c.direction = cap.direction;
                c.height = cap.height;
                c.radius = cap.radius;
                copy = c;
            }
            else if (src is BoxCollider box)
            {
                var b = newColliderGo.AddComponent<BoxCollider>();
                b.center = box.center;
                b.size = box.size;
                copy = b;
            }
            else if (src is SphereCollider sph)
            {
                var s = newColliderGo.AddComponent<SphereCollider>();
                s.center = sph.center;
                s.radius = sph.radius;
                copy = s;
            }
            else if (src is MeshCollider meshCol && meshCol.sharedMesh != null)
            {
                var m = newColliderGo.AddComponent<MeshCollider>();
                m.sharedMesh = meshCol.sharedMesh;
                m.convex = meshCol.convex;
                m.cookingOptions = meshCol.cookingOptions;
                copy = m;
            }

            if (copy != null)
            {
                copy.sharedMaterial = src.sharedMaterial;
                _instancedColliders.Add(copy);
            }
            else
            {
                Object.Destroy(newColliderGo);
            }
        }
    }

    void CreateRootInstance()
    {
        if (_root != null)
        {
            return;
        }

        _root = RootPool.Count > 0 ? RootPool.Pop() : new GameObject();
        _root.name = ModelPrefab.name;
        _root.transform.parent = FeatureManager.FeatureRoot.transform;
        _rootTransform.ApplyTo(_root.transform);
    }

    /// <summary>
    /// This should be called before this feature is interacted with.
    /// </summary>
    void CreateModelInstance()
    {
        if (_model != null)
        {
            return;
        }
        DestroyColliders();

        CreateRootInstance();
        _model = GetPooledObject(ModelPrefab);
        _originalScale = _model.transform.localScale;
        FeatureEntity = _model.GetOrAddComponent<FeatureEntity>();
        FeatureEntity.EntityId = EntityId;
        _model.transform.parent = _root.transform;
        _model.transform.localPosition = Vector3.zero;
        _modelTransform.Combine(_model.transform);
        _model.SetActive(true);
        TagParticleCategory();
        _renderers = _model.GetComponentsInChildren<Renderer>(true);
        // Components like PrefabRandomizer might spawn additional meshes on Start(), so only schedule a next-frame refresh when present.
        if (PrefabHasRandomizer(ModelPrefab))
        {
            SharedGameObject.Instance.StartCoroutine(RefreshRenderersListNextFrame());
        }
    }

    private IEnumerator RefreshRenderersListNextFrame()
    {
        yield return null;

        if (_model != null)
        {
            _renderers = _model.GetComponentsInChildren<Renderer>(true);
        }
    }

    private void DestroyColliders()
    {
        if (_instancedColliders != null)
        {
            foreach (var collider in _instancedColliders)
            {
                if (collider != null)
                {
                    Object.Destroy(collider.gameObject);
                }
            }
            _instancedColliders = null;
        }
    }

    public void DestroyFeature(bool dontReturnToPool = false)
    {
        if (_instanceHandle.IsValid)
        {
            ResourceInstanceRenderer.Remove(ref _instanceHandle);
        }

        DestroyColliders();
        LightweightTransform.Release(_rootTransform);
        if (_combatCanvas != null)
        {
            FeatureManager.ReturnCombatCanvas(_combatCanvas);
        }

        if (_canvas != null)
        {
            FeatureManager.ReturnCanvas(_canvas);
        }

        if (_label != null)
        {
            FeatureManager.ReturnLabel(_label);
        }

        if (_root != null)
        {
            if (dontReturnToPool)
            {
                GameObject.Destroy(_root);
            }
            else
            {
                ReturnObjectsToPool();
            }
        }
    }

    public void ShowHealthbar(float health, float maxHealth)
    {
        CombatCanvas.gameObject.SetActive(true);
        UpdateHealthbar(health, maxHealth);
    }

    public void ShowShield(float shield, float MaxSupplies)
    {
        CombatCanvas.gameObject.SetActive(true);
        UpdateShieldbar(shield, MaxSupplies);
    }


    public void UpdateHealthbar(float health, float maxHealth)
    {
        CombatCanvas.sliderValue = Mathf.RoundToInt(health);
        CombatCanvas.sliderMax = Mathf.RoundToInt(maxHealth);
        CombatCanvas.UpdateSlider(Color.white);
    }

    public void UpdateShieldbar(float shield, float MaxSupplies)
    {
        CombatCanvas.sliderValue = Mathf.RoundToInt(shield);
        CombatCanvas.sliderMax = Mathf.RoundToInt(MaxSupplies);
        CombatCanvas.UpdateSlider((Color.blue + Color.white) / 2);
    }


    public void HideHealthbar()
    {
        if (_combatCanvas != null)
        {
            _combatCanvas.gameObject.SetActive(false);
        }
    }

    public Vector3 GetRootPosition()
    {
        if (_root != null)
        {
            return _root.transform.position;
        }

        return _rootTransform.localPosition;
    }

    public void SetRootPosition(Vector3 position)
    {
        _rootTransform.localPosition = position;
        if (_root != null)
        {
            _root.transform.localPosition = position;
        }

        if (_instanceHandle.IsValid)
        {
            ResourceInstanceRenderer.UpdateTransform(_instanceHandle, GetModelTransform());
        }
    }

    public void SetRootRotation(Quaternion rotation)
    {
        _rootTransform.localRotation = rotation;
        if (_root != null)
        {
            _root.transform.localRotation = rotation;
        }

        if (_instanceHandle.IsValid)
        {
            ResourceInstanceRenderer.UpdateTransform(_instanceHandle, GetModelTransform());
        }
    }

    public Matrix4x4 GetModelTransform()
    {
        if (_model != null)
        {
            return _model.transform.localToWorldMatrix;
        }

        return _modelTransform.GetLocalToWorldMatrix();
    }

    public Matrix4x4 GetRootTransform()
    {
        if (_root != null)
        {
            return _root.transform.localToWorldMatrix;
        }

        return _rootTransform.GetLocalToWorldMatrix();
    }

    public Renderer[] GetRenderers()
    {
        return _renderers;
    }

    public void WillDespawn(bool animateDeath)
    {
        if (animateDeath)
        {
            // Play death animation then delete
            BitCraft.VFX.FeatureDestroyAnimator.Instance.Take(this);
        }
        else if (!_isDespawning)
        {
            // Delete right away
            _isDespawning = true;
            DestroyFeature();
        }
    }

    #region GameObject Pool
    class PrefabPoolInstance
    {
        public Stack<GameObject> Pool;
        public int LastAccessedFrame;
    }

    private const int MAX_TOTAL_OBJECTS_IN_POOL = 1000;
    private const int MAX_INSTANCES_OF_OBJECT_IN_POOL = 30;
    private const int MAX_ROOT_OBJECTS_IN_POOL = 1000;

    private const float DeadImpostorFallbackCullScreenHeight = 0.015f;
    private const float DeadImpostorExtendMinScreenHeight = 0.12f;
    private const string InvisibleFallbackShaderName = "BitCraft/Fallback/Invisible";
    private const string InternalErrorShaderName = "Hidden/InternalErrorShader";
    private static bool _hasParsedImpostorFixArg;
    private static bool _disableImpostorLodFix;

    private static Stack<GameObject> RootPool = new Stack<GameObject>(256);
    private static Dictionary<GameObject, PrefabPoolInstance> PrefabPools = new Dictionary<GameObject, PrefabPoolInstance>(128);
    private static readonly Dictionary<GameObject, bool> PrefabHasRandomizerCache = new Dictionary<GameObject, bool>(128);
    private static readonly Dictionary<GameObject, bool> PrefabHasDeadLodCache = new Dictionary<GameObject, bool>(128);
    private static readonly Dictionary<GameObject, bool> PrefabHasVfxSourceCache = new Dictionary<GameObject, bool>(128);
    private static readonly Dictionary<GameObject, RandomizeResourceScale> PrefabRandomScaleCache = new Dictionary<GameObject, RandomizeResourceScale>(128);
    private static int ObjectsInPool;
    private static Transform _PoolRootTransform;
    private static Transform PoolRootTransform
    {
        get
        {
            if (_PoolRootTransform == null)
            {
                var go = new GameObject("Feature Pool");
                Object.DontDestroyOnLoad(go);
                go.SetActive(false);
                _PoolRootTransform = go.transform;
            }
            return _PoolRootTransform;
        }
    }

    private static GameObject GetPooledObject(GameObject prefab)
    {
        if (PrefabPools.TryGetValue(prefab, out var pool))
        {
            pool.LastAccessedFrame = Time.frameCount;
            if (pool.Pool.Count > 0)
            {
                ObjectsInPool--;
                return pool.Pool.Pop();
            }
        }
        var instance = GameObject.Instantiate(prefab);
        StripDeadImpostorLods(prefab, instance);
        return instance;
    }

    private static RandomizeResourceScale GetPrefabRandomizerScale(GameObject prefab)
    {
        if (prefab == null)
        {
            return null;
        }

        if (!PrefabRandomScaleCache.TryGetValue(prefab, out var randomizer))
        {
            randomizer = prefab.GetComponentInChildren<RandomizeResourceScale>(true);
            PrefabRandomScaleCache[prefab] = randomizer;
        }

        return randomizer;
    }

    private static bool PrefabHasRandomizer(GameObject prefab)
    {
        if (prefab == null)
        {
            return false;
        }

        if (!PrefabHasRandomizerCache.TryGetValue(prefab, out var hasRandomizer))
        {
            hasRandomizer = prefab.GetComponentInChildren<PrefabRandomizer>(true) != null;
            PrefabHasRandomizerCache[prefab] = hasRandomizer;
        }

        return hasRandomizer;
    }

    private static void StripDeadImpostorLods(GameObject prefab, GameObject instance)
    {
        if (prefab == null || instance == null || IsImpostorLodFixDisabled())
        {
            return;
        }

        if (!PrefabHasDeadLodCache.TryGetValue(prefab, out var hasDeadLod))
        {
            hasDeadLod = InspectHasDeadTrailingLod(prefab);
            PrefabHasDeadLodCache[prefab] = hasDeadLod;
        }

        if (!hasDeadLod)
        {
            return;
        }

        var lodGroups = instance.GetComponentsInChildren<LODGroup>(true);
        for (var i = 0; i < lodGroups.Length; i++)
        {
            var lodGroup = lodGroups[i];
            if (lodGroup == null)
            {
                continue;
            }

            var lods = lodGroup.GetLODs();
            var validCount = lods.Length;
            while (validCount > 1 && IsDeadStrippedLod(lods[validCount - 1]))
            {
                validCount--;
            }

            if (validCount >= lods.Length)
            {
                continue;
            }

            for (var deadIdx = validCount; deadIdx < lods.Length; deadIdx++)
            {
                var deadRenderers = lods[deadIdx].renderers;
                if (deadRenderers == null)
                {
                    continue;
                }

                for (var r = 0; r < deadRenderers.Length; r++)
                {
                    var deadRenderer = deadRenderers[r];
                    if (deadRenderer == null)
                    {
                        continue;
                    }

                    deadRenderer.enabled = false;
                    var deadGo = deadRenderer.gameObject;
                    if (deadGo != lodGroup.gameObject && !GameObjectHasValidLodRenderer(deadGo, lods, validCount))
                    {
                        deadGo.SetActive(false);
                    }
                }
            }

            var rebuilt = new LOD[validCount];
            System.Array.Copy(lods, rebuilt, validCount);
            if (rebuilt[validCount - 1].screenRelativeTransitionHeight >= DeadImpostorExtendMinScreenHeight)
            {
                rebuilt[validCount - 1].screenRelativeTransitionHeight = DeadImpostorFallbackCullScreenHeight;
            }

            lodGroup.SetLODs(rebuilt);
            if (lodGroup.size <= 0f)
            {
                lodGroup.RecalculateBounds();
            }
        }
    }

    private static bool IsImpostorLodFixDisabled()
    {
        if (!_hasParsedImpostorFixArg)
        {
            _hasParsedImpostorFixArg = true;
            var args = System.Environment.GetCommandLineArgs();
            for (var i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "-noImpostorLodFix", System.StringComparison.OrdinalIgnoreCase))
                {
                    _disableImpostorLodFix = true;
                    break;
                }
            }
        }

        return _disableImpostorLodFix;
    }

    private static bool GameObjectHasValidLodRenderer(GameObject targetGo, LOD[] lods, int validCount)
    {
        for (var i = 0; i < validCount; i++)
        {
            var renderers = lods[i].renderers;
            if (renderers == null)
            {
                continue;
            }

            for (var r = 0; r < renderers.Length; r++)
            {
                if (renderers[r] != null && renderers[r].gameObject == targetGo)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool InspectHasDeadTrailingLod(GameObject prefab)
    {
        var lodGroups = prefab.GetComponentsInChildren<LODGroup>(true);
        for (var i = 0; i < lodGroups.Length; i++)
        {
            var lodGroup = lodGroups[i];
            if (lodGroup == null)
            {
                continue;
            }

            var lods = lodGroup.GetLODs();
            if (lods.Length > 1 && IsDeadStrippedLod(lods[lods.Length - 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDeadStrippedLod(in LOD lod)
    {
        var renderers = lod.renderers;
        if (renderers == null || renderers.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < renderers.Length; i++)
        {
            if (!IsDeadStrippedRenderer(renderers[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDeadStrippedRenderer(Renderer r)
    {
        if (r == null)
        {
            return true;
        }

        if (r is MeshRenderer)
        {
            if (!r.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null)
            {
                return true;
            }
        }

        var mats = r.sharedMaterials;
        if (mats == null || mats.Length == 0)
        {
            return true;
        }

        for (var i = 0; i < mats.Length; i++)
        {
            var mat = mats[i];
            if (mat != null && mat.shader != null &&
                mat.shader.name != InvisibleFallbackShaderName &&
                mat.shader.name != InternalErrorShaderName)
            {
                return false;
            }
        }

        return true;
    }

    private void ReturnObjectsToPool()
    {
        if (_root != null)
        {
            if (RootPool.Count < MAX_ROOT_OBJECTS_IN_POOL)
            {
                RootPool.Push(_root);
                _root.transform.parent = PoolRootTransform;
            }
            else
            {
                GameObject.Destroy(_root);
            }
            _root = null;
        }

        if (_model != null)
        {
            if (!PrefabPools.TryGetValue(ModelPrefab, out var pool))
            {
                pool = new PrefabPoolInstance();
                pool.Pool = new Stack<GameObject>(32);
                PrefabPools.Add(ModelPrefab, pool);
            }
            if (pool.Pool.Count < MAX_INSTANCES_OF_OBJECT_IN_POOL)
            {
                DestroyColliders();
                pool.Pool.Push(_model);
                _model.transform.localScale = _originalScale;
                _model.transform.parent = PoolRootTransform;
                ObjectsInPool++;
            }
            else
            {
                GameObject.Destroy(_model);
            }
            _model = null;
        }

        if (ObjectsInPool > MAX_TOTAL_OBJECTS_IN_POOL)
        {
            //Delete oldest-accessed pools
            var oldestAccessedObjects = PrefabPools.Select(a => (a.Key, a.Value.LastAccessedFrame)).ToList();
            oldestAccessedObjects.Sort((a, b) => a.LastAccessedFrame - b.LastAccessedFrame);
            for (int i = 0; i < oldestAccessedObjects.Count; i++)
            {
                var prefab = oldestAccessedObjects[i].Key;
                var evictPool = PrefabPools[prefab];
                PrefabPools.Remove(prefab);
                foreach (var go in evictPool.Pool)
                {
                    GameObject.Destroy(go);
                }
                ObjectsInPool -= evictPool.Pool.Count;
                evictPool.Pool.Clear();
                if (ObjectsInPool < MAX_TOTAL_OBJECTS_IN_POOL)
                {
                    break;
                }
            }
        }

        //        #region Sanity check
        //#if UNITY_EDITOR
        //        if (++SanityCheckCounter % 1000 == 0)
        //        {
        //            Debug.LogError("Sanity check");
        //            SanityCheckCounter = 0;
        //            int count = PrefabPools.Select(a => a.Value.Pool.Count).Sum();
        //            Debug.Assert(count == ObjectsInPool, $"There are {count} objects in pool, but we expect there to be {ObjectsInPool}");
        //        }
        //#endif
        //        #endregion
    }

    //#if UNITY_EDITOR
    //    private static int SanityCheckCounter;
    //#endif

    //public static void LogPoolStats()
    //{
    //    System.Text.StringBuilder sb = new System.Text.StringBuilder(1024);
    //    sb.AppendLine("Feature pool stats:");
    //    foreach (var prefab in PrefabPools)
    //    {
    //        sb.AppendLine($"{prefab.Key.name} - {prefab.Value.Pool.Count}");
    //    }
    //    Debug.LogError(sb.ToString());
    //}
    #endregion

    public static void ClearPools()
    {
        while (RootPool.Count > 0)
        {
            GameObject.Destroy(RootPool.Pop());
        }

        foreach (var prefabPool in PrefabPools.Values)
        {
            foreach (var pooledObject in prefabPool.Pool)
            {
                GameObject.Destroy(pooledObject);
            }
            prefabPool.Pool.Clear();
        }

        PrefabPools.Clear();
        PrefabHasRandomizerCache.Clear();
        PrefabHasDeadLodCache.Clear();
        PrefabHasVfxSourceCache.Clear();
        PrefabRandomScaleCache.Clear();
        ResourceInstanceRenderer.ClearAll();
        ObjectsInPool = 0;

        if (_PoolRootTransform != null)
        {
            GameObject.Destroy(_PoolRootTransform.gameObject);
            _PoolRootTransform = null;
        }

    }
}
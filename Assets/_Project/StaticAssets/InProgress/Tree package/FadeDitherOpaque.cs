using System.Collections;
using UnityEngine;
using System.Linq;
using BitCraft;
using BitCraft._Project.StaticAssets.InProgress.Tree_package;

public class FadeDitherOpaque : MonoBehaviour
{
    public float fadeSpeed;
    private Renderer renderer;
    private MaterialPropertyBlock block;
    private Coroutine Fading = null;
    public bool isTrunk = false;
    private FadeDitherOpaque[] _branchColliders;

    private bool _hiddenByTrunk = false;
    private bool _hiddenByCollider = false;
    private bool _hiddenByHotkey = false;
    private bool _initialized = false;
    private bool _beingChopped;
    private bool _fallVisibilityOverride;
    private bool _fadeActive;
    private FeatureEntity _resource;

    private static readonly int FadeOutPropId = Shader.PropertyToID("_FadeOut");

    public float trunkColliderScale = 0.33f;

    private float _currentFade = 1f;
    private bool _hasPropertyBlock;
    private bool _needsBlockWhenOpaque;

    private float CurrentFade => _currentFade;
    private float FadeTarget => _hiddenByHotkey || (!_beingChopped && !_fallVisibilityOverride && (_hiddenByCollider || _hiddenByTrunk)) ? 0f : 1f;

    private Collider _resourceCollider;
    private Vector2 _resourceColliderScaleAndOffset;

    private FadeDitherOpaqueLOD _lodGroup;

    private static bool MaterialNeedsOpaqueOverride(Renderer r)
    {
        if (r == null)
        {
            return false;
        }

        var mats = r.sharedMaterials;
        for (int i = 0; i < mats.Length; i++)
        {
            var mat = mats[i];
            if (mat != null && mat.HasProperty(FadeOutPropId) && mat.GetFloat(FadeOutPropId) < 0.999f)
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyFade(float fade)
    {
        _currentFade = fade;
        if (renderer == null)
        {
            return;
        }

        // Clearing the MaterialPropertyBlock when fully opaque restores URP SRP Batching for idle trees.
        if (fade >= 1f && !_needsBlockWhenOpaque)
        {
            if (_hasPropertyBlock)
            {
                renderer.SetPropertyBlock(null);
                _hasPropertyBlock = false;
            }
            return;
        }

        block ??= new MaterialPropertyBlock();
        block.SetFloat(FadeOutPropId, fade);
        renderer.SetPropertyBlock(block);
        _hasPropertyBlock = true;
    }

    void Start()
    {
        renderer = GetComponentInParent<Renderer>(true);
        // Cached once in Start() (tree materials are not swapped at runtime).
        _needsBlockWhenOpaque = MaterialNeedsOpaqueOverride(renderer);
        ApplyFade(1f);

        _lodGroup = transform.GetComponentInParent<FadeDitherOpaqueLOD>();
        _resource = GetComponentInParent<FeatureEntity>();
        _initialized = true;
        SetChopping(_resource != null && _resource.EntityId != 0 && _resource.EntityId == TreeTopVisibility.ChoppingEntityId);

        if (isTrunk)
        {
            // Peer trunks can have different collider states. Propagating between them creates a recursive update cycle.
            _branchColliders = transform.parent.GetComponentsInChildren<FadeDitherOpaque>(true)
                .Where(fdo => fdo != this && !fdo.isTrunk).ToArray();

            Transform treeRoot = null;
            if (_resource != null)
            {
                treeRoot = _resource.transform;
            }

            if (treeRoot == null)
            {
                // There used to be an error log here, but interior walls use this script and it works fine.
                return;
            }

            var colliders = treeRoot.GetComponentsInChildren<Collider>();
            var resLayer = LayerMask.NameToLayer("ResourceColliders");
            foreach (var col in colliders)
            {
                if (col.gameObject.layer == resLayer)
                {
                    _resourceCollider = col;
                    _resourceColliderScaleAndOffset.x = col.transform.localScale.y;
                    _resourceColliderScaleAndOffset.y = col.transform.localPosition.y;
                    break;
                }
            }
        }

        TreeTopVisibility.Register(this);
        UpdateFade();
    }

    void OnEnable()
    {
        if (_initialized)
        {
            SetChopping(_resource != null && _resource.EntityId != 0 && _resource.EntityId == TreeTopVisibility.ChoppingEntityId);
            TreeTopVisibility.Register(this);
            UpdateFade();
        }
    }

    void OnDisable()
    {
        if (_initialized)
        {
            TreeTopVisibility.Unregister(this);
            StopAllCoroutines();
            Fading = null;

            bool wasHiddenByCollider = _hiddenByCollider;
            bool wasHiddenByHotkey = _hiddenByHotkey;

            _hiddenByCollider = false;
            _hiddenByTrunk = false;
            _fallVisibilityOverride = false;
            _hiddenByHotkey = false;
            _beingChopped = false;

            if (wasHiddenByHotkey && _resourceCollider != null)
            {
                _resourceCollider.enabled = true;
            }

            if (isTrunk && wasHiddenByCollider && _resourceCollider != null)
            {
                var localScale = _resourceCollider.transform.localScale;
                localScale.y = _resourceColliderScaleAndOffset.x;
                _resourceCollider.transform.localScale = localScale;

                var localPos = _resourceCollider.transform.localPosition;
                localPos.y = _resourceColliderScaleAndOffset.y;
                _resourceCollider.transform.localPosition = localPos;
            }

            ApplyFade(1f);

            if (_fadeActive)
            {
                _fadeActive = false;
                if (_lodGroup != null)
                {
                    _lodGroup.DeactivatePart();
                }
            }
        }
    }

    public void SetChopping(bool chopping)
    {
        if (_beingChopped == chopping)
        {
            return;
        }

        _beingChopped = chopping;
        if (_initialized)
        {
            UpdateFade();
        }
    }

    public void SetFallVisibilityOverride(bool visible)
    {
        _fallVisibilityOverride = visible;
        if (visible && _initialized && !_hiddenByHotkey && CurrentFade < 1f)
        {
            ApplyFade(1f);
        }

        UpdateFade();
    }

    public void SetHiddenByHotkey(bool hidden)
    {
        if (_hiddenByHotkey == hidden)
        {
            return;
        }

        _hiddenByHotkey = hidden;
        if (_resourceCollider != null)
        {
            _resourceCollider.enabled = !hidden;
        }
        UpdateFade();
    }

    void OnTriggerEnter(Collider other)
    {
        _hiddenByCollider = true;

        if (isTrunk && _resourceCollider != null)
        {
            var localScale = _resourceCollider.transform.localScale;
            localScale.y = _resourceColliderScaleAndOffset.x * trunkColliderScale;
            _resourceCollider.transform.localScale = localScale;

            var localPos = _resourceCollider.transform.localPosition;
            localPos.y = _resourceColliderScaleAndOffset.y * trunkColliderScale;
            _resourceCollider.transform.localPosition = localPos;
        }
        UpdateFade();
    }

    void OnTriggerExit(Collider other)
    {
        _hiddenByCollider = false;

        if (isTrunk && _resourceCollider != null)
        {
            var localScale = _resourceCollider.transform.localScale;
            localScale.y = _resourceColliderScaleAndOffset.x;
            _resourceCollider.transform.localScale = localScale;

            var localPos = _resourceCollider.transform.localPosition;
            localPos.y = _resourceColliderScaleAndOffset.y;
            _resourceCollider.transform.localPosition = localPos;
        }
        UpdateFade();
    }

    void UpdateFade()
    {
        if (!_initialized || !isActiveAndEnabled)
        {
            return;
        }

        if (isTrunk)
        {
            foreach (var branch in _branchColliders)
            {
                if (branch != null && branch._hiddenByTrunk != _hiddenByCollider)
                {
                    branch._hiddenByTrunk = _hiddenByCollider;
                    branch.UpdateFade();
                }
            }
        }

        if (!_fadeActive && (FadeTarget < 1f || CurrentFade < 1f))
        {
            _fadeActive = true;
            _lodGroup?.ActivatePart();
        }

        if (_fadeActive && CurrentFade >= 1f && FadeTarget >= 1f)
        {
            _fadeActive = false;
            _lodGroup?.DeactivatePart();
        }

        if (Fading == null && CurrentFade != FadeTarget)
        {
            Fading = StartCoroutine(FadeToTarget());
        }
    }

    IEnumerator FadeToTarget()
    {
        while (CurrentFade != FadeTarget)
        {
            float fadeDither = Mathf.Lerp(CurrentFade, FadeTarget, fadeSpeed * Time.deltaTime);
            if (Mathf.Abs(fadeDither - FadeTarget) < 0.05f)
            {
                fadeDither = FadeTarget;
            }
            ApplyFade(fadeDither);
            yield return null;
        }
        if (_fadeActive && FadeTarget >= 1f)
        {
            _fadeActive = false;
            _lodGroup?.DeactivatePart();
        }
        Fading = null;
    }
}

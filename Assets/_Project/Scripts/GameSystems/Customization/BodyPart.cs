using System;
using System.Collections.Generic;
using UnityEngine;


// Used for any default piece that can show player skin or not

[CreateAssetMenu(menuName = "Customization/BodyPart")]
public class BodyPart : AttachmentPart
{
    public bool showsSkin;
    public bool isHiddenPart;

    private bool IsIntentionallyHidden =>
        isHiddenPart &&
        mesh == null &&
        !showsSkin &&
        (materialVariants == null || materialVariants.Length == 0);

    public override void SetMesh(SkinnedMeshRenderer r, int index)
    {
        if (IsIntentionallyHidden)
        {
            r.sharedMesh = null;
            return;
        }

        base.SetMesh(r, index);
    }

    public void SetMesh(SkinnedMeshRenderer r, Material skinMaterial, int index)
    {
        if (IsIntentionallyHidden)
        {
            r.sharedMesh = null;
            return;
        }

        if (mesh == null)
        {
            Debug.LogError($"{name}: BodyPart mesh is missing.");
            r.sharedMesh = null;
            return;
        }

        r.sharedMesh = mesh;

        if (!TryGetClothingMaterials(index, out var clothingMaterials))
        {
            return;
        }

        if (!showsSkin)
        {
            r.materials = clothingMaterials;
            return;
        }

        var materials = new Material[clothingMaterials.Length + 1];
        for (int i = 0; i < clothingMaterials.Length; i++)
        {
            materials[i] = clothingMaterials[i];
        }
        materials[materials.Length - 1] = skinMaterial;
        r.materials = materials;
    }

    private static readonly Dictionary<(Material source, Color32 color), Material> SkinMaterialCache = new();

    private static Material GetOrCreateTintedSkinMaterial(Material source, Color color)
    {
        if (source == null)
        {
            return null;
        }

        var key = (source, (Color32)color);
        if (!SkinMaterialCache.TryGetValue(key, out var tinted) || tinted == null)
        {
            tinted = new Material(source)
            {
                name = $"{source.name} (CachedSkin)",
                color = color,
            };
            SkinMaterialCache[key] = tinted;
        }

        return tinted;
    }

    public void SetSkin(SkinnedMeshRenderer r, Material m, Color color)
    {
        if (!showsSkin)
        {
            return;
        }

        if (mesh == null)
        {
            Debug.LogError($"{name}: Cannot set skin because BodyPart mesh is missing.");
            return;
        }

        var sharedMaterials = r.sharedMaterials;
        if (sharedMaterials.Length == 0)
        {
            Debug.LogError($"{name}: Cannot set skin because renderer has no materials.");
            return;
        }

        if (sharedMaterials.Length != mesh.subMeshCount)
        {
            Debug.LogError($"{name}: Expected {mesh.subMeshCount} renderer materials but found {sharedMaterials.Length} when setting skin.");
            return;
        }

        var skinIndex = sharedMaterials.Length - 1;
        var tintedSkin = GetOrCreateTintedSkinMaterial(m, color);
        if (!ReferenceEquals(sharedMaterials[skinIndex], tintedSkin))
        {
            sharedMaterials[skinIndex] = tintedSkin;
            r.sharedMaterials = sharedMaterials;
        }
    }

    public void SetSkin(SkinnedMeshRenderer r, Material m, string color)
    {
        if (!showsSkin)
        {
            return;
        }
        if (ColorUtility.TryParseHtmlString(color, out var colorValue))
        {
            SetSkin(r, m, colorValue);
        }
        else
        {
            Debug.LogError($"Bad skin color format {color}");
        }
    }

    public override void SetVariant(SkinnedMeshRenderer r, int index)
    {
        if (IsIntentionallyHidden)
        {
            return;
        }

        ReplaceClothingMaterials(r, index);
    }

    public override void SetVariantColor(SkinnedMeshRenderer r, Color? color, Vector4? emission)
    {
        if (IsIntentionallyHidden || (!color.HasValue && !emission.HasValue))
        {
            return;
        }

        if (!TryGetRuntimeClothingMaterials(r, out var materials, out var clothingMaterialCount))
        {
            return;
        }

        for (int i = 0; i < clothingMaterialCount; i++)
        {
            if (materials[i] == null)
            {
                continue;
            }

            if (color.HasValue)
            {
                materials[i].color = color.Value;
            }
            if (emission.HasValue)
            {
                materials[i].SetVector(EmissionColorPropId, emission.Value);
            }
        }
    }

    public override void SetVariantColor(SkinnedMeshRenderer r, string color, string emission)
    {
        Vector4? emissionValue = null;
        Color? colorValue = null;

        if (!string.IsNullOrEmpty(emission))
        {
            if (StringToHDR(emission, out var ev))
            {
                emissionValue = ev;
            }
            else
            {
                Debug.LogError($"Bad color format for emission {emission}");
            }
        }
        if (!string.IsNullOrEmpty(color))
        {
            if (ColorUtility.TryParseHtmlString(color, out var cv))
            {
                colorValue = cv;
            }
            else
            {
                Debug.LogError($"Bad color format for color {color}");
            }
        }
        SetVariantColor(r, colorValue, emissionValue);
    }

    public IEnumerable<string> GetConfigurationErrors()
    {
        if (IsIntentionallyHidden)
        {
            yield break;
        }

        if (mesh == null)
        {
            yield return "Mesh is missing.";
            yield break;
        }

        if (showsSkin && mesh.subMeshCount < 1)
        {
            yield return $"Mesh submesh count must be at least 1 when skin is enabled, but was {mesh.subMeshCount}.";
            yield break;
        }

        var expectedClothingMaterialCount = GetExpectedClothingMaterialCount(logErrors: false);
        if (expectedClothingMaterialCount < 0)
        {
            yield break;
        }

        if ((materialVariants == null || materialVariants.Length == 0) && expectedClothingMaterialCount == 0)
        {
            yield break;
        }

        if (materialVariants == null || materialVariants.Length == 0)
        {
            yield return $"No material variants are configured, but the mesh expects {expectedClothingMaterialCount} clothing materials.";
            yield break;
        }

        for (int i = 0; i < materialVariants.Length; i++)
        {
            var clothingMaterials = materialVariants[i]?.clothingMaterials ?? Array.Empty<Material>();
            if (clothingMaterials.Length != expectedClothingMaterialCount)
            {
                yield return $"Variant {i} has {clothingMaterials.Length} clothing materials, expected {expectedClothingMaterialCount} from mesh submeshes.";
                continue;
            }

            for (int j = 0; j < clothingMaterials.Length; j++)
            {
                if (clothingMaterials[j] == null)
                {
                    yield return $"Variant {i} clothing material slot {j} is missing a material reference.";
                }
            }
        }
    }

    private void ReplaceClothingMaterials(SkinnedMeshRenderer r, int index)
    {
        if (!TryGetClothingMaterials(index, out var clothingMaterials))
        {
            return;
        }

        var materials = r.sharedMaterials;
        var expectedRendererMaterialCount = clothingMaterials.Length + (showsSkin ? 1 : 0);
        if (materials.Length != expectedRendererMaterialCount)
        {
            Debug.LogError($"{name}: Renderer has {materials.Length} materials but expected {expectedRendererMaterialCount} for variant {index}.");
            return;
        }

        for (int i = 0; i < clothingMaterials.Length; i++)
        {
            materials[i] = clothingMaterials[i];
        }
        r.sharedMaterials = materials;
    }

    private bool TryGetRuntimeClothingMaterials(SkinnedMeshRenderer r, out Material[] materials, out int clothingMaterialCount)
    {
        materials = r.materials;
        clothingMaterialCount = 0;

        if (mesh == null)
        {
            Debug.LogError($"{name}: Cannot read clothing materials because BodyPart mesh is missing.");
            return false;
        }

        if (materials.Length != mesh.subMeshCount)
        {
            Debug.LogError($"{name}: Expected {mesh.subMeshCount} renderer materials but found {materials.Length}.");
            return false;
        }

        clothingMaterialCount = showsSkin ? materials.Length - 1 : materials.Length;
        if (clothingMaterialCount < 0)
        {
            Debug.LogError($"{name}: Computed an invalid clothing material count of {clothingMaterialCount}.");
            return false;
        }

        return true;
    }

    private bool TryGetClothingMaterials(int index, out Material[] clothingMaterials)
    {
        var expectedClothingMaterialCount = GetExpectedClothingMaterialCount();
        if (expectedClothingMaterialCount < 0)
        {
            clothingMaterials = Array.Empty<Material>();
            return false;
        }

        if ((materialVariants == null || materialVariants.Length == 0) && expectedClothingMaterialCount == 0)
        {
            clothingMaterials = Array.Empty<Material>();
            return true;
        }

        clothingMaterials = GetClothingMaterialsForIndex(index);

        if (clothingMaterials.Length != expectedClothingMaterialCount)
        {
            Debug.LogError($"{name}: Variant {index} has {clothingMaterials.Length} clothing materials, expected {expectedClothingMaterialCount} from mesh submeshes.");
            return false;
        }

        return true;
    }

    private int GetExpectedClothingMaterialCount(bool logErrors = true)
    {
        if (mesh == null)
        {
            if (logErrors)
            {
                Debug.LogError($"{name}: Cannot determine material count because BodyPart mesh is missing.");
            }
            return -1;
        }

        if (showsSkin && mesh.subMeshCount < 1)
        {
            if (logErrors)
            {
                Debug.LogError($"{name}: Mesh submesh count must be at least 1 when skin is enabled, but was {mesh.subMeshCount}.");
            }
            return -1;
        }

        return mesh.subMeshCount - (showsSkin ? 1 : 0);
    }
}

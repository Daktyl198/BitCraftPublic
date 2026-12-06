using System;
using System.Collections;
using System.Collections.Generic;
using BitCraft.Spacetime;
using Sirenix.OdinInspector;
using SpacetimeDB;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace BitCraft
{
    public class DamageVignette : MonoBehaviour
    {
        [SerializeField]
        private float persistDuration = 3.0f;

        [SerializeField]
        private float fadeDuration = 1.0f;

        [SerializeField]
        private ScriptableRendererFeature[] vignetteFeatures;

        private static readonly int DamageVignettePropId = Shader.PropertyToID("_DamageVignette");

        private void Start()
        {
            SpacetimeService.OnConnect += OnConnect;
            Shader.SetGlobalFloat(DamageVignettePropId, 0.0f);
            SetFeaturesActive(false);
        }

        private void OnDisable()
        {
            StopAllCoroutines();
            Shader.SetGlobalFloat(DamageVignettePropId, 0.0f);
            SetFeaturesActive(false);
        }

        private void OnDestroy()
        {
            SpacetimeService.OnConnect -= OnConnect;
            if (SpacetimeService.conn != null)
            {
                SpacetimeService.conn.Db.HealthState.OnUpdate -= OnHealthUpdate;
            }

            Shader.SetGlobalFloat(DamageVignettePropId, 0.0f);
            SetFeaturesActive(false);
        }

        private void SetFeaturesActive(bool active)
        {
            if (vignetteFeatures == null)
            {
                return;
            }

            for (int i = 0; i < vignetteFeatures.Length; i++)
            {
                if (vignetteFeatures[i] != null)
                {
                    vignetteFeatures[i].SetActive(active);
                }
            }
        }

        private void OnConnect(DbConnection connection, Identity identity, string arg3)
        {
            SpacetimeService.conn.Db.HealthState.OnUpdate += OnHealthUpdate;
            SpacetimeService.OnConnect -= OnConnect;
        }

        private void OnHealthUpdate(EventContext context, HealthState oldrow, HealthState newrow)
        {
            if (newrow.EntityId != Player.LocalEntityId)
            {
                return;
            }

            if (newrow.Health >= oldrow.Health)
            {
                return;
            }

            OnDamageTaken();
        }

        [Button]
        private void OnDamageTaken()
        {
            StopAllCoroutines();
            StartCoroutine(DamageAnim());
        }

        private IEnumerator DamageAnim()
        {
            SetFeaturesActive(true);
            Shader.SetGlobalFloat(DamageVignettePropId, 1.0f);

            yield return new WaitForSeconds(persistDuration);

            var elapsed = 0f;

            while (elapsed < fadeDuration)
            {
                var a = elapsed / fadeDuration;
                Shader.SetGlobalFloat(DamageVignettePropId, 1.0f - a);

                yield return null;
                elapsed += Time.deltaTime;
            }

            Shader.SetGlobalFloat(DamageVignettePropId, 0.0f);
            SetFeaturesActive(false);
        }
    }
}
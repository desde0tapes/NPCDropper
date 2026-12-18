using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using Reptile;
using UnityEngine;

namespace NPCDropper
{
    [BepInPlugin("com.desdezerotapes.npcdropper", "NPC Dropper", "1.3.0")]
    public class NPCDropperPlugin : BaseUnityPlugin
    {
        private ConfigEntry<bool> _modEnabled;
        private ConfigEntry<string> _characterName;
        private ConfigEntry<int> _outfitIndex;
        private ConfigEntry<KeyCode> _dropHotkey;
        private ConfigEntry<string> _bundleDirectory;
        private ConfigEntry<string> _emoteName;
        private ConfigEntry<bool> _hideBuiltInMoveStyles;

        // Scaling Configs
        private ConfigEntry<bool> _resizeEnabled;
        private ConfigEntry<float> _rootScale;
        private ConfigEntry<float> _visualScale;

        private static Type _boeType = null;
        private static bool _boeSearched = false;

        // Prefab cache
        private Dictionary<string, GameObject> _prefabCache = new Dictionary<string, GameObject>();

        // Spawned NPCs
        private List<GameObject> _spawnedNPCs = new List<GameObject>();

        // Vanilla shader
        private Shader _cachedVanillaShader = null;

        private void Awake()
        {
            _modEnabled = Config.Bind("General", "Enable", true, "Enable or disable the NPC Dropper mod.");

            // Handle config changes
            _modEnabled.SettingChanged += OnModEnabledChanged;

            _characterName = Config.Bind("General", "CharacterName", "paste your name of cbb here", "The exact name of the character bundle (without the .cbb extension).");

            // Allowed outfit indexes
            _outfitIndex = Config.Bind("General", "OutfitIndex", 0,
                new ConfigDescription("Select the outfit index to spawn the NPC with (0 = Default, 1 = Autumn, 2 = Winter, 3 = Spring).",
                new AcceptableValueList<int>(0, 1, 2, 3)));

            _dropHotkey = Config.Bind("General", "DropHotkey", KeyCode.Keypad9, "Press this key to drop the NPC at your current location.");

            // Configuration Manager button
            Config.Bind("General", "Delete Last Spawned", false,
                new ConfigDescription("Click this button to delete the last NPC you dropped.",
                null, new ConfigurationManagerAttributes { CustomDrawer = DrawDeleteLastButton, HideDefaultButton = true }));

            // Default bundle directory
            string defaultBundlePath = Path.Combine(Paths.BepInExRootPath, "NPCDropper");

            _bundleDirectory = Config.Bind("Directories", "BundleDirectory", defaultBundlePath, "The folder path where the .cbb files are located.");

            // Create bundle directory if missing
            if (!Directory.Exists(_bundleDirectory.Value))
            {
                Directory.CreateDirectory(_bundleDirectory.Value);
            }

            _emoteName = Config.Bind("General", "EmoteName", "softBounce1",
                "The animation or emote string to play when dropping the NPC (e.g., sit, lieDown, softBounceX, crouchingIdle, or a Bunch of Emotes custom anim name).");

            _hideBuiltInMoveStyles = Config.Bind("General", "Hide Built-In MoveStyles", true,
                "Hide built-in character movestyle meshes (builtin_inlines, builtin_bmx, builtin_skate) on spawned NPCs to prevent clipping.");

            // Scaling Configs
            _resizeEnabled = Config.Bind("Scaling", "Enable Resizing", false, "Enable or disable custom scaling applied to dropped NPCs.");
            _rootScale = Config.Bind("Scaling", "Root Scale", 1.0f, new ConfigDescription("Scale applied to the NPC's main root transform.", new AcceptableValueRange<float>(0.01f, 20.0f)));
            _visualScale = Config.Bind("Scaling", "Visual Prefab Scale", 1.0f, new ConfigDescription("Scale applied directly to the NPC's character mesh container (characterVisual).", new AcceptableValueRange<float>(0.01f, 20.0f)));

            Logger.LogInfo("Plugin NPCDropper version 1.3.0 is loaded!");
        }

        private void OnModEnabledChanged(object sender, EventArgs e)
        {
            if (!_modEnabled.Value)
            {
                DestroyAllSpawnedNPCs();
                Logger.LogInfo("Mod disabled. All spawned NPCs have been removed.");
            }
        }

        private void Update()
        {
            if (!_modEnabled.Value) return;

            if (Input.GetKeyDown(_dropHotkey.Value))
            {
                DropNPC();
            }
        }

        // Configuration Manager button
        private void DrawDeleteLastButton(ConfigEntryBase entry)
        {
            if (GUILayout.Button("DELETE LAST NPC", GUILayout.ExpandWidth(true)))
            {
                DeleteLastNPC();
            }
        }

        private void DeleteLastNPC()
        {
            // Remove destroyed NPC references
            _spawnedNPCs.RemoveAll(npc => npc == null);

            if (_spawnedNPCs.Count > 0)
            {
                int lastIndex = _spawnedNPCs.Count - 1;
                GameObject lastNPC = _spawnedNPCs[lastIndex];

                if (lastNPC != null)
                {
                    Destroy(lastNPC);
                    Logger.LogInfo("Deleted the last spawned NPC.");
                }

                _spawnedNPCs.RemoveAt(lastIndex);
            }
            else
            {
                Logger.LogInfo("No spawned NPCs to delete.");
            }
        }

        private void DropNPC()
        {
            Player player = WorldHandler.instance?.GetCurrentPlayer();
            if (player == null)
            {
                Logger.LogWarning("Player not found. You must be in-game to drop an NPC.");
                return;
            }

            // Vanilla shader
            if (_cachedVanillaShader == null)
            {
                try
                {
                    var charMats = player.CharacterConstructor?.GetCharacterMaterials();
                    if (charMats != null)
                    {
                        foreach (Material m in charMats)
                        {
                            if (m != null && m.shader != null && m.shader.name != "Standard" && !m.shader.name.Contains("Error"))
                            {
                                _cachedVanillaShader = m.shader;
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("Could not fetch pure vanilla shader from CharacterConstructor: " + ex.Message);
                }
            }

            // Remove destroyed NPC references
            _spawnedNPCs.RemoveAll(npc => npc == null);

            string charName = _characterName.Value;
            GameObject characterPrefab = null;

            // Check prefab cache
            if (_prefabCache.TryGetValue(charName, out var cachedPrefab) && cachedPrefab != null)
            {
                characterPrefab = cachedPrefab;
            }
            else
            {
                // Load prefab from bundle
                string filePath = Path.Combine(_bundleDirectory.Value, charName + ".cbb");
                if (!File.Exists(filePath))
                {
                    Logger.LogError($"Character bundle not found! Looked for: {filePath}");
                    return;
                }

                AssetBundle bundle = null;
                bool loadedByUs = false;

                try
                {
                    // CrewBoom bundle check
                    var loadedBundles = AssetBundle.GetAllLoadedAssetBundles();
                    foreach (var b in loadedBundles)
                    {
                        // Match bundle name
                        if (string.Equals(b.name, charName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(b.name, charName + ".cbb", StringComparison.OrdinalIgnoreCase))
                        {
                            bundle = b;
                            Logger.LogInfo($"Found bundle '{charName}' already loaded in memory by CrewBoom. Using existing instance.");
                            break;
                        }
                    }

                    // Load bundle if needed
                    if (bundle == null)
                    {
                        bundle = AssetBundle.LoadFromFile(filePath);
                        if (bundle != null)
                        {
                            loadedByUs = true;
                        }
                        else
                        {
                            Logger.LogError("Failed to load the AssetBundle in memory.");
                            return;
                        }
                    }

                    GameObject[] allAssets = bundle.LoadAllAssets<GameObject>();
                    characterPrefab = allAssets.FirstOrDefault(a => a != null && a.GetComponents<Component>().Any(c => c != null && c.GetType().Name == "CharacterDefinition"));

                    if (characterPrefab == null)
                    {
                        Logger.LogError("No valid CharacterDefinition prefab found inside the bundle.");
                        return;
                    }

                    // Cache prefab
                    _prefabCache[charName] = characterPrefab;
                }
                catch (Exception ex)
                {
                    Logger.LogError($"An error occurred while loading the bundle: {ex.Message}");
                    return;
                }
                finally
                {
                    // Unload only bundles loaded by this mod
                    if (loadedByUs && bundle != null)
                    {
                        // Keep loaded assets alive
                        bundle.Unload(false);
                    }
                }
            }

            // Spawn NPC
            try
            {
                GameObject npcInstance = Instantiate(characterPrefab, player.transform.position, player.transform.rotation);
                npcInstance.layer = LayerMask.NameToLayer("NPC");

                // Scaling
                if (_resizeEnabled.Value)
                {
                    // Root scale
                    float targetRootScale = Mathf.Max(0.01f, _rootScale.Value);
                    npcInstance.transform.localScale = new Vector3(targetRootScale, targetRootScale, targetRootScale);

                    // Visual scale
                    Transform visualTransform = npcInstance.transform.Find("characterVisual") ?? npcInstance.transform.Find("visuals");
                    if (visualTransform != null)
                    {
                        float targetVisualScale = Mathf.Max(0.01f, _visualScale.Value);
                        visualTransform.localScale = new Vector3(targetVisualScale, targetVisualScale, targetVisualScale);
                    }
                    else
                    {
                        Logger.LogWarning("Could not find 'characterVisual' or 'visuals' child to apply Visual Scale on NPC.");
                    }
                }

                // Track spawned NPC
                _spawnedNPCs.Add(npcInstance);

                // Get CharacterDefinition
                Component charDef = npcInstance.GetComponents<Component>().FirstOrDefault(c => c != null && c.GetType().Name == "CharacterDefinition");
                if (charDef != null)
                {
                    SkinnedMeshRenderer[] renderers = GetFieldValue<SkinnedMeshRenderer[]>(charDef, "Renderers");
                    Array outfits = GetFieldValue<Array>(charDef, "Outfits");

                    if (outfits != null && outfits.Length > 0 && renderers != null)
                    {
                        int safeOutfitIndex = Mathf.Clamp(_outfitIndex.Value, 0, outfits.Length - 1);
                        object selectedOutfit = outfits.GetValue(safeOutfitIndex);

                        if (selectedOutfit != null)
                        {
                            bool[] enabledRenderers = GetFieldValue<bool[]>(selectedOutfit, "EnabledRenderers");
                            Array materialContainers = GetFieldValue<Array>(selectedOutfit, "MaterialContainers");

                            for (int i = 0; i < renderers.Length; i++)
                            {
                                SkinnedMeshRenderer currentRenderer = renderers[i];
                                if (currentRenderer == null) continue;

                                bool isVisible = enabledRenderers != null && i < enabledRenderers.Length && enabledRenderers[i];
                                currentRenderer.gameObject.SetActive(isVisible);

                                if (isVisible && materialContainers != null && i < materialContainers.Length)
                                {
                                    object matContainer = materialContainers.GetValue(i);
                                    if (matContainer != null)
                                    {
                                        Material[] materials = GetFieldValue<Material[]>(matContainer, "Materials");
                                        bool[] useShaderForMaterial = GetFieldValue<bool[]>(matContainer, "UseShaderForMaterial");

                                        if (materials != null)
                                        {
                                            // THE PROPER CREWBOOM SHADER FIX LOGIC
                                            for (int m = 0; m < materials.Length; m++)
                                            {
                                                Material mat = materials[m];
                                                if (mat == null || mat.shader == null) continue;

                                                bool useGameShader = false;

                                                // Use CrewBoom shader flags
                                                if (useShaderForMaterial != null && m < useShaderForMaterial.Length)
                                                {
                                                    useGameShader = useShaderForMaterial[m];
                                                }
                                                else
                                                {
                                                    // Legacy bundle fallback
                                                    if (mat.shader.name == "Standard" || mat.shader.name == "Hidden/InternalErrorShader" || mat.shader.name.Contains("Error") || mat.shader.name == "Reptile/Character")
                                                    {
                                                        useGameShader = true;
                                                    }
                                                }

                                                // Apply vanilla shader when requested
                                                if (useGameShader && _cachedVanillaShader != null)
                                                {
                                                    mat.shader = _cachedVanillaShader;
                                                }
                                            }

                                            currentRenderer.sharedMaterials = materials;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                if (_hideBuiltInMoveStyles.Value)
                {
                    HideBuiltInMoveStyles(npcInstance);
                }

                ApplyEmote(npcInstance, _emoteName.Value, player);

                Logger.LogInfo($"Successfully dropped NPC: {charName} with Outfit {_outfitIndex.Value}");
            }
            catch (Exception ex)
            {
                Logger.LogError($"An error occurred while dropping the NPC: {ex.Message}");
            }
        }

        private void HideBuiltInMoveStyles(GameObject npcInstance)
        {
            if (npcInstance == null) return;

            string[] builtInNames =
            {
                "builtin_inlines",
                "builtin_bmx",
                "builtin_skate"
            };

            int hiddenCount = 0;
            foreach (Transform child in npcInstance.GetComponentsInChildren<Transform>(true))
            {
                if (child == null) continue;

                string lowerName = child.name.ToLowerInvariant();
                foreach (string target in builtInNames)
                {
                    if (lowerName == target && child.gameObject.activeSelf)
                    {
                        child.gameObject.SetActive(false);
                        hiddenCount++;
                        break;
                    }
                }
            }

            if (hiddenCount > 0)
            {
                Logger.LogInfo($"Hid {hiddenCount} built-in movestyle object(s) on NPC.");
            }
        }

        private static T GetFieldValue<T>(object obj, string memberName)
        {
            if (obj == null) return default;
            Type type = obj.GetType();

            FieldInfo field = type.GetField(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null)
            {
                object val = field.GetValue(obj);
                if (val is T typedVal) return typedVal;
            }

            PropertyInfo prop = type.GetProperty(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop != null)
            {
                object val = prop.GetValue(obj, null);
                if (val is T typedVal) return typedVal;
            }

            return default;
        }

        private void DestroyAllSpawnedNPCs()
        {
            foreach (var npc in _spawnedNPCs)
            {
                if (npc != null)
                {
                    Destroy(npc);
                }
            }
            _spawnedNPCs.Clear();
        }

        private void ApplyEmote(GameObject npcInstance, string emoteName, Player player)
        {
            if (string.IsNullOrWhiteSpace(emoteName)) return;

            Animator npcAnimator = npcInstance.GetComponentInChildren<Animator>();
            if (npcAnimator == null)
            {
                npcAnimator = npcInstance.AddComponent<Animator>();
            }

            // Disable root motion
            npcAnimator.applyRootMotion = false;
            npcAnimator.enabled = true;

            // Check Bunch of Emotes controller
            RuntimeAnimatorController boeController = GetBoEController();

            if (boeController != null)
            {
                npcAnimator.runtimeAnimatorController = boeController;

                int boeHash = GetBoEStateHash(emoteName);
                if (boeHash != 0)
                {
                    npcAnimator.Play(boeHash, 0, 0f);
                    Logger.LogInfo($"Playing Bunch of Emotes clip '{emoteName}' on NPC.");
                    return;
                }
            }

            // Fall back to the player animator
            if (npcAnimator.runtimeAnimatorController == null && player != null)
            {
                Animator playerAnimator = player.GetComponentInChildren<Animator>();
                if (playerAnimator != null && playerAnimator.runtimeAnimatorController != null)
                {
                    npcAnimator.runtimeAnimatorController = playerAnimator.runtimeAnimatorController;
                }
            }

            if (npcAnimator.runtimeAnimatorController != null)
            {
                int stateHash = Animator.StringToHash(emoteName);
                npcAnimator.Play(stateHash, 0, 0f);
                Logger.LogInfo($"Playing animation state '{emoteName}' on NPC.");
            }
            else
            {
                Logger.LogWarning("Could not resolve a valid RuntimeAnimatorController to apply the emote.");
            }
        }

        private static Type GetBoEType()
        {
            if (!_boeSearched)
            {
                _boeSearched = true;
                if (Chainloader.PluginInfos.TryGetValue("com.Dragsun.BunchOfEmotes", out var pluginInfo))
                {
                    if (pluginInfo != null && pluginInfo.Instance != null)
                    {
                        _boeType = pluginInfo.Instance.GetType();
                    }
                }
            }
            return _boeType;
        }

        private RuntimeAnimatorController GetBoEController()
        {
            Type boe = GetBoEType();
            if (boe == null) return null;

            FieldInfo field = boe.GetField("myAnim", BindingFlags.Public | BindingFlags.Static);
            if (field != null)
            {
                return field.GetValue(null) as RuntimeAnimatorController;
            }
            return null;
        }

        private int GetBoEStateHash(string emoteName)
        {
            Type boe = GetBoEType();
            if (boe == null) return 0;

            FieldInfo field = boe.GetField("myCustomAnims2", BindingFlags.Public | BindingFlags.Static);
            if (field != null)
            {
                var dict = field.GetValue(null) as System.Collections.IDictionary;
                if (dict != null)
                {
                    foreach (System.Collections.DictionaryEntry entry in dict)
                    {
                        if (entry.Value is string animName && string.Equals(animName, emoteName, StringComparison.OrdinalIgnoreCase))
                        {
                            return (int)entry.Key;
                        }
                    }
                }
            }
            return 0;
        }
    }

    // Configuration Manager attributes
    public class ConfigurationManagerAttributes
    {
        public Action<ConfigEntryBase> CustomDrawer;
        public bool? HideDefaultButton;
        public bool? ShowAlpha;
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Text;
using NitroxClient.Debuggers.Drawer;
using NitroxClient.MonoBehaviours;
using NitroxClient.Unity.Helper;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace NitroxClient.Debuggers;

[ExcludeFromCodeCoverage]
public class SceneDebugger : AbstractDebugger
{
    private const int WINDOW_ID = 423;
    private const string SCENES_TAB = "Scenes";
    private const string INSPECTOR_TAB = "Hierarchy & GameObject";
    private const float HIERARCHY_ROW_HEIGHT = 32f;
    private const float HIERARCHY_REFRESH_INTERVAL = 0.5f;

    private readonly DrawerManager drawerManager;
    public GameObject SelectedObject { get; private set; }
    private int selectedComponentID;
    private Scene selectedScene;
    private GameObject hierarchyParent;

    private bool showUnityMethods;
    private bool showSystemMethods;

    private Vector2 gameObjectScrollPos;
    private Vector2 hierarchyScrollPos;
    private readonly List<GameObject> hierarchyObjects = [];
    private readonly List<(GameObject Object, string Name, bool HasChildren)> visibleHierarchyRows = [];
    private Scene cachedHierarchyScene;
    private GameObject cachedHierarchyParent;
    private float nextHierarchyRefresh;
    private int firstVisibleHierarchyIndex;
    private int hierarchyObjectCount;

    private readonly Dictionary<int, bool> componentsVisibilityByID = [];
    private readonly Dictionary<int, FieldInfo[]> cachedFieldsByComponentID = [];
    private readonly Dictionary<int, MethodInfo[]> cachedMethodsByComponentID = [];
    private readonly Dictionary<int, IDictionary<Type, bool>> enumVisibilityByComponentIDAndEnumType = [];

    public SceneDebugger() : base(WINDOW_ID, Mathf.Min(1050f, Screen.width * 0.95f), null, KeyCode.S, true, false, false, GUISkinCreationOptions.DERIVEDCOPY)
    {
        drawerManager = new DrawerManager(this);
        ActiveTab = AddTab(SCENES_TAB, RenderTabScenes);
        AddTab(INSPECTOR_TAB, RenderTabInspector);
    }

    protected override void OnSetSkin(GUISkin skin)
    {
        base.OnSetSkin(skin);

        skin.SetCustomStyle("sceneLoaded", skin.label, s =>
        {
            s.normal = new GUIStyleState { textColor = Color.green };
            s.fontStyle = FontStyle.Bold;
        });

        skin.SetCustomStyle("loadScene", skin.button, s => { s.fixedWidth = 60; });

        skin.SetCustomStyle("fillMessage", skin.label, s =>
        {
            s.stretchWidth = true;
            s.stretchHeight = true;
            s.fontSize = 16;
            s.alignment = TextAnchor.MiddleCenter;
            s.fontStyle = FontStyle.Italic;
            s.wordWrap = true;
        });

        skin.SetCustomStyle("breadcrumb", skin.label, s =>
        {
            s.fontSize = 14;
            s.fontStyle = FontStyle.Bold;
            s.clipping = TextClipping.Clip;
        });

        skin.SetCustomStyle("breadcrumbNav", skin.box, s =>
        {
            s.stretchWidth = false;
            s.fixedWidth = 100;
        });

        skin.SetCustomStyle("options", skin.textField, s =>
        {
            s.fixedWidth = 200;
            s.margin = new RectOffset(8, 8, 4, 4);
        });

        skin.SetCustomStyle("options_label", skin.label, s => { s.alignment = TextAnchor.MiddleLeft; });

        skin.SetCustomStyle("bold", skin.label, s =>
        {
            s.alignment = TextAnchor.LowerLeft;
            s.fontStyle = FontStyle.Bold;
        });

        skin.SetCustomStyle("boxHighlighted", skin.box, s =>
        {
            Texture2D result = new(1, 1);
            result.SetPixels(new[] { new Color(1f, 0.9f, 0f, 0.25f) });
            result.Apply();
            s.normal.background = result;
        });

        skin.SetCustomStyle("hierarchyRow", skin.box, s =>
        {
            s.margin = new RectOffset(2, 2, 0, 0);
            s.padding = new RectOffset(4, 4, 2, 2);
        });

        skin.SetCustomStyle("hierarchyRowSelected", skin.box, s =>
        {
            s.margin = new RectOffset(2, 2, 0, 0);
            s.padding = new RectOffset(4, 4, 2, 2);
            Texture2D background = new(1, 1);
            background.SetPixel(0, 0, new Color(0.1f, 0.5f, 0.7f, 0.45f));
            background.Apply();
            s.normal.background = background;
        });

        skin.SetCustomStyle("hierarchySelected", skin.button, s =>
        {
            s.alignment = TextAnchor.MiddleLeft;
            s.fontStyle = FontStyle.Bold;
            s.normal.textColor = Color.cyan;
            s.clipping = TextClipping.Clip;
            s.margin = new RectOffset();
        });

        skin.SetCustomStyle("hierarchyEntry", skin.label, s =>
        {
            s.alignment = TextAnchor.MiddleLeft;
            s.clipping = TextClipping.Clip;
        });

        skin.SetCustomStyle("hierarchyParentEntry", skin.label, s =>
        {
            s.alignment = TextAnchor.MiddleLeft;
            s.fontStyle = FontStyle.Bold;
            s.clipping = TextClipping.Clip;
        });

        skin.SetCustomStyle("hierarchyOpen", skin.button, s => { s.margin = new RectOffset(); });
    }

    private void RenderTabScenes()
    {
        using (new GUILayout.VerticalScope("box"))
        {
            GUILayout.Label("All scenes", "header");
            int maxSceneCount = Math.Max(SceneManager.sceneCount, SceneManager.sceneCountInBuildSettings);
            for (int i = 0; i < maxSceneCount + 1; i++)
            {
                // Getting the DontDestroyOnLoad though the NitroxBootstrapper instance
                Scene currentScene = i == maxSceneCount ? NitroxBootstrapper.Instance.gameObject.scene : SceneManager.GetSceneAt(i);

                bool isSelected = selectedScene.IsValid() && currentScene == selectedScene;
                bool isLoaded = currentScene.isLoaded;
                bool isDDOLScene = currentScene.name == "DontDestroyOnLoad";

                using (new GUILayout.HorizontalScope("box"))
                {
                    if (GUILayout.Button($"{(isSelected ? ">> " : "")}{i}: {(isDDOLScene ? currentScene.name : currentScene.path.TruncateLeft(35))}", isLoaded ? "sceneLoaded" : "label"))
                    {
                        selectedScene = currentScene;
                        hierarchyParent = null;
                        hierarchyScrollPos = Vector2.zero;
                        UpdateSelectedObject(null);
                        ActiveTab = GetTab(INSPECTOR_TAB).Value;
                    }

                    if (isLoaded)
                    {
                        if (!isDDOLScene && GUILayout.Button("Unload", "loadScene"))
                        {
                            SceneManager.UnloadSceneAsync(i);
                        }
                    }
                    else
                    {
                        if (!isDDOLScene && GUILayout.Button("Load", "loadScene"))
                        {
                            SceneManager.LoadSceneAsync(i);
                        }
                    }
                }
            }
        }
    }

    private void RenderTabInspector()
    {
        if (selectedScene.IsValid() && !selectedScene.isLoaded)
        {
            hierarchyParent = null;
            UpdateSelectedObject(null);
        }

        float contentHeight = Mathf.Max(100f, Mathf.Min(Screen.height * 0.8f, MaxHeight) - 65f);
        float hierarchyWidth = Mathf.Clamp(Screen.width * 0.25f, 160f, 300f);
        using (new GUILayout.HorizontalScope(GUILayout.Height(contentHeight)))
        {
            using (new GUILayout.VerticalScope(GUILayout.Width(hierarchyWidth)))
            {
                RenderTabHierarchy(hierarchyWidth, Mathf.Max(1f, contentHeight - 60f));
            }

            RenderTabGameObject();
        }
    }

    private void RenderTabHierarchy(float hierarchyWidth, float listHeight)
    {
        using (new GUILayout.HorizontalScope("box"))
        {
            StringBuilder breadcrumbBuilder = new();
            if (hierarchyParent)
            {
                Transform parent = hierarchyParent.transform;
                while (parent)
                {
                    breadcrumbBuilder.Insert(0, '/');
                    breadcrumbBuilder.Insert(0, string.IsNullOrEmpty(parent.name) ? "<no-name>" : parent.name);
                    parent = parent.parent;
                }
            }

            breadcrumbBuilder.Insert(0, "//");
            GUILayout.Label(breadcrumbBuilder.ToString().TruncateLeft(30), "breadcrumb", GUILayout.Width(Mathf.Max(30f, hierarchyWidth - 120f)));

            using (new GUILayout.HorizontalScope("breadcrumbNav"))
            {
                if (GUILayout.Button("<<"))
                {
                    hierarchyParent = null;
                    hierarchyScrollPos = Vector2.zero;
                }

                if (GUILayout.Button("<") && hierarchyParent)
                {
                    Transform parent = hierarchyParent.transform.parent;
                    hierarchyParent = parent ? parent.gameObject : null;
                    hierarchyScrollPos = Vector2.zero;
                }
            }
        }

        using (new GUILayout.VerticalScope("box"))
        {
            if (selectedScene.IsValid() && selectedScene.isLoaded)
            {
                if (Event.current.type == EventType.Layout)
                {
                    RefreshHierarchyRows(listHeight);
                }

                using GUILayout.ScrollViewScope scroll = new(hierarchyScrollPos, GUILayout.Height(listHeight));
                hierarchyScrollPos = scroll.scrollPosition;
                GUILayout.Space(firstVisibleHierarchyIndex * HIERARCHY_ROW_HEIGHT);
                foreach ((GameObject child, string name, bool hasChildren) in visibleHierarchyRows)
                {
                    bool isSelected = child == SelectedObject;
                    using (new GUILayout.HorizontalScope(isSelected ? "hierarchyRowSelected" : "hierarchyRow", GUILayout.Height(HIERARCHY_ROW_HEIGHT)))
                    {
                        string style = isSelected ? "hierarchySelected" : hasChildren ? "hierarchyParentEntry" : "hierarchyEntry";
                        float entryWidth = Mathf.Max(30f, hierarchyWidth - (hasChildren ? 95f : 30f));
                        if (GUILayout.Button($"{(isSelected ? "> " : "")}{name}", style, GUILayout.Width(entryWidth), GUILayout.Height(24f)) && child)
                        {
                            UpdateSelectedObject(child);
                        }

                        if (hasChildren && GUILayout.Button("Open >", "hierarchyOpen", GUILayout.Width(60f), GUILayout.Height(24f)) && child)
                        {
                            hierarchyParent = child;
                            hierarchyScrollPos = Vector2.zero;
                        }
                    }
                }
                GUILayout.Space(Mathf.Max(0, hierarchyObjectCount - firstVisibleHierarchyIndex - visibleHierarchyRows.Count) * HIERARCHY_ROW_HEIGHT);
            }
            else
            {
                GUILayout.Label($"No loaded scene selected\nChoose a loaded scene in '{SCENES_TAB}'", "fillMessage");
            }
        }
    }

    private void RefreshHierarchyRows(float listHeight)
    {
        int objectCount = hierarchyParent ? hierarchyParent.transform.childCount : selectedScene.rootCount;
        if (cachedHierarchyScene != selectedScene || cachedHierarchyParent != hierarchyParent ||
            hierarchyObjects.Count != objectCount || Time.realtimeSinceStartup >= nextHierarchyRefresh)
        {
            hierarchyObjects.Clear();
            if (hierarchyParent)
            {
                Transform parent = hierarchyParent.transform;
                for (int i = 0; i < parent.childCount; i++)
                {
                    hierarchyObjects.Add(parent.GetChild(i).gameObject);
                }
            }
            else
            {
                if (hierarchyObjects.Capacity <= objectCount)
                {
                    hierarchyObjects.Capacity = objectCount + 1;
                }
                selectedScene.GetRootGameObjects(hierarchyObjects);
            }

            cachedHierarchyScene = selectedScene;
            cachedHierarchyParent = hierarchyParent;
            nextHierarchyRefresh = Time.realtimeSinceStartup + HIERARCHY_REFRESH_INTERVAL;
        }

        hierarchyObjectCount = hierarchyObjects.Count;
        int visibleRowCount = Mathf.CeilToInt(listHeight / HIERARCHY_ROW_HEIGHT) + 2;
        firstVisibleHierarchyIndex = Mathf.Clamp(Mathf.FloorToInt(hierarchyScrollPos.y / HIERARCHY_ROW_HEIGHT) - 1, 0, Mathf.Max(0, hierarchyObjectCount - visibleRowCount));
        int lastVisibleIndex = Mathf.Min(hierarchyObjectCount, firstVisibleHierarchyIndex + visibleRowCount);

        visibleHierarchyRows.Clear();
        for (int i = firstVisibleHierarchyIndex; i < lastVisibleIndex; i++)
        {
            GameObject child = hierarchyObjects[i];
            string name = child ? child.name : "<destroyed>";
            visibleHierarchyRows.Add((child, string.IsNullOrEmpty(name) ? "<no-name>" : name, child && child.transform.childCount > 0));
        }
    }

    private void RenderTabGameObject()
    {
        using (new GUILayout.VerticalScope("box", GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true)))
        {
            if (!SelectedObject)
            {
                GUILayout.Label("No selected GameObject\nSelect an object in the hierarchy", "fillMessage");
                return;
            }

            using GUILayout.ScrollViewScope scroll = new(gameObjectScrollPos);
            gameObjectScrollPos = scroll.scrollPosition;

            using (new GUILayout.HorizontalScope())
            {
                GUILayout.Label($"GameObject: {SelectedObject.name}", "bold", GUILayout.Height(25));
                GUILayout.Space(5);
                if (GUILayout.Button("State to clipboard"))
                {
                    GUIUtility.systemCopyBuffer = SelectedObject.GetStateAsTextForComparison();
                }
            }

            foreach (Component component in SelectedObject.GetComponents<Component>())
            {
                int componentId = component.GetInstanceID();

                using (new GUILayout.VerticalScope(selectedComponentID == componentId ? "boxHighlighted" : "box"))
                {
                    if (!componentsVisibilityByID.TryGetValue(componentId, out bool visible))
                    {
                        visible = componentsVisibilityByID[componentId] = component is Transform or RectTransform; // Transform should be visible by default
                    }

                    Type componentType = component.GetType();
                    MonoBehaviour monoBehaviour = component as MonoBehaviour;

                    using (new GUILayout.HorizontalScope(GUILayout.Height(12f)))
                    {
                        if (monoBehaviour)
                        {
                            monoBehaviour.enabled = GUILayout.Toggle(monoBehaviour.enabled, GUIContent.none, GUILayout.Width(15));
                        }

                        GUILayout.Label(componentType.Name, "bold", GUILayout.Height(20));
                        NitroxGUILayout.Separator();

                        if (GUILayout.Button("Show / Hide", GUILayout.Width(100)))
                        {
                            componentsVisibilityByID[component.GetInstanceID()] = visible = !visible;
                        }
                    }

                    GUILayout.Space(5);

                    if (visible)
                    {
                        GUILayout.Space(10);
                        if (!drawerManager.TryDraw(component))
                        {
                            if (monoBehaviour)
                            {
                                DrawFields(monoBehaviour);
                                GUILayout.Space(20);
                                DrawMonoBehaviourMethods(monoBehaviour);
                            }
                            else
                            {
                                NitroxGUILayout.Separator();
                                GUILayout.Label("This component is not yet supported");
                                GUILayout.Space(10);
                            }
                        }
                    }

                    GUILayout.Space(3);
                }
            }
        }
    }

    private void DrawFields(UnityEngine.Object target)
    {
        if (!cachedFieldsByComponentID.TryGetValue(target.GetInstanceID(), out FieldInfo[] fields))
        {
            fields = cachedFieldsByComponentID[target.GetInstanceID()] = target.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
        }

        foreach (FieldInfo field in fields)
        {
            object fieldValue = field.GetValue(target);

            using (new GUILayout.HorizontalScope("box", GUILayout.MinHeight(35)))
            {
                GUILayout.Label($"[{field.FieldType.ToString().Split('.').Last()}]: {field.Name}", "options_label");
                NitroxGUILayout.Separator();

                if (fieldValue is Component component)
                {
                    if (GUILayout.Button("Goto"))
                    {
                        JumpToComponent(component);
                    }
                }
                else if (fieldValue != null && (field.FieldType.IsArray || typeof(IList).IsAssignableFrom(field.FieldType)))
                {
                    IList list = (IList)field.GetValue(target);
                    GUILayout.Box($"Length: {list.Count}", GUILayout.Width(NitroxGUILayout.VALUE_WIDTH));
                }
                else if (fieldValue != null && (typeof(IDictionary).IsAssignableFrom(field.FieldType)))
                {
                    IDictionary dict = (IDictionary)field.GetValue(target);
                    GUILayout.Box($"Length: {dict.Count}", GUILayout.Width(NitroxGUILayout.VALUE_WIDTH));
                }
                else if (drawerManager.TryDrawEditor(fieldValue, out object editedValue))
                {
                    field.SetValue(target, editedValue);
                }
                else if (!drawerManager.TryDraw(fieldValue))
                {
                    GUILayout.FlexibleSpace();

                    switch (fieldValue)
                    {
                        case null:
                            GUILayout.Box("Field is null", GUILayout.Width(NitroxGUILayout.VALUE_WIDTH));
                            break;
                        case ScriptableObject scriptableObject:
                            if (GUILayout.Button(field.Name, GUILayout.Width(NitroxGUILayout.VALUE_WIDTH)))
                            {
                                DrawFields(scriptableObject);
                            }

                            break;
                        case GameObject gameObject:
                            if (GUILayout.Button(field.Name, GUILayout.Width(NitroxGUILayout.VALUE_WIDTH)))
                            {
                                UpdateSelectedObject(gameObject);
                            }

                            break;
                        case bool boolValue:
                            if (GUILayout.Button(boolValue.ToString(), GUILayout.Width(NitroxGUILayout.VALUE_WIDTH)))
                            {
                                field.SetValue(target, !boolValue);
                            }

                            break;
                        case short:
                        case ushort:
                        case int:
                        case uint:
                        case long:
                        case ulong:
                        case float:
                        case double:
                            field.SetValue(target, NitroxGUILayout.ConvertibleField((IConvertible)fieldValue));
                            break;
                        case Enum enumValue:
                            DrawEnum(target, field, enumValue);
                            break;
                        default:
                            GUILayout.TextArea(fieldValue.ToString(), "options", GUILayout.Width(NitroxGUILayout.VALUE_WIDTH));
                            break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Draws an enum field on a component.
    /// </summary>
    /// <param name="target">The target containing the field.</param>
    /// <param name="field">The enum field</param>
    /// <param name="enumValue">The selected enum value.</param>
    private void DrawEnum(UnityEngine.Object target, FieldInfo field, Enum enumValue)
    {
        // This is the first time enountering this target type
        if (!enumVisibilityByComponentIDAndEnumType.TryGetValue(target.GetInstanceID(), out IDictionary<Type, bool> enumVisibilityByType))
        {
            // Add an empty subdictionary, it will be handled by the statement below.
            enumVisibilityByType = new Dictionary<Type, bool>();
            enumVisibilityByComponentIDAndEnumType.Add(target.GetInstanceID(), enumVisibilityByType);
        }

        // This is the first time we are encountering this enum type on this component
        if (!enumVisibilityByType.TryGetValue(field.FieldType, out _))
        {
            enumVisibilityByType.Add(field.FieldType, false);
        }

        using (new GUILayout.VerticalScope())
        {
            using (new GUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();

                // Toggle the visibility and save it in the subdictionary
                if (GUILayout.Button("Show / Hide", GUILayout.Width(NitroxGUILayout.VALUE_WIDTH)))
                {
                    enumVisibilityByType[field.FieldType] = !enumVisibilityByType[field.FieldType];
                }
            }

            // Show the enum list.
            if (enumVisibilityByType[field.FieldType])
            {
                GUILayout.Space(5);
                using (new GUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();
                    field.SetValue(target, NitroxGUILayout.EnumPopup(enumValue, 250));
                }
            }
        }
    }

    private void DrawMonoBehaviourMethods(MonoBehaviour monoBehaviour)
    {
        using (new GUILayout.HorizontalScope("box"))
        {
            showSystemMethods = GUILayout.Toggle(showSystemMethods, "Show System inherit methods", GUILayout.Height(25));
            showUnityMethods = GUILayout.Toggle(showUnityMethods, "Show Unity inherit methods", GUILayout.Height(25));
        }

        if (!cachedMethodsByComponentID.TryGetValue(monoBehaviour.GetInstanceID(), out MethodInfo[] methods))
        {
            methods = cachedMethodsByComponentID[monoBehaviour.GetInstanceID()] = monoBehaviour.GetType().GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy)
                                                                                               .OrderBy(m => m.Name).ToArray();
        }

        foreach (MethodInfo method in methods)
        {
            string methodAssemblyName = method.DeclaringType != null ? method.DeclaringType.Assembly.GetName().Name : string.Empty;
            if (!(!showSystemMethods && (methodAssemblyName.Contains("System") || methodAssemblyName.Contains("mscorlib"))) &&
                !(!showUnityMethods && methodAssemblyName.Contains("UnityEngine")))
            {
                using (new GUILayout.VerticalScope("box"))
                {
                    GUILayout.Label(method.ToString());

                    if (method.GetParameters().Length != 0) // TODO: Allow methods with parameters to be called.
                    {
                        continue;
                    }

                    if (GUILayout.Button("Invoke", GUILayout.MaxWidth(150)))
                    {
                        object result = method.Invoke(method.IsStatic ? null : monoBehaviour, Array.Empty<object>());
                        Log.InGame($"Invoked method {method.Name}");

                        if (method.ReturnType != typeof(void))
                        {
                            Log.InGame(result != null ? $"Returned: '{result}'" : "Return value was NULL.");
                        }
                    }
                }
            }
        }
    }

    public void UpdateSelectedObject(GameObject item)
    {
        if (!item || SelectedObject != item)
        {
            SelectedObject = item;
            selectedComponentID = 0;
            gameObjectScrollPos = Vector2.zero;
        }

        if (item)
        {
            Scene scene = item.scene;
            Transform parent = item.transform.parent;
            GameObject newHierarchyParent = parent ? parent.gameObject : null;
            if (selectedScene != scene || hierarchyParent != newHierarchyParent)
            {
                selectedScene = scene;
                hierarchyParent = newHierarchyParent;
                hierarchyScrollPos = Vector2.zero;
            }
        }
    }

    public void InspectGameObject(GameObject item)
    {
        UpdateSelectedObject(item);
        ActiveTab = GetTab(INSPECTOR_TAB).Value;
        Enabled = true;
    }

    public void JumpToComponent(Component item)
    {
        UpdateSelectedObject(item.gameObject);
        selectedComponentID = item.GetInstanceID();
    }
}

using System;
using System.Threading;
using Chinese_Name.constants;
using Chinese_Name.lineage;
using Chinese_Name.utils;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Chinese_Name.ui;

internal sealed class MilitaryCommandStatusView : MonoBehaviour
{
    private const string TooltipId = "cn_military_command_status";
    private static Action<Tooltip, string, string> _setDescription;

    private Actor _actor;
    private Transform _grid;
    private StatusEffectButton _prefab;
    private MilitaryCommandStatusIcon _icon;
    private int _pending;
    private int _tier;

    internal static void RegisterTooltip()
    {
        _setDescription = AccessTools.MethodDelegate<Action<Tooltip, string, string>>(
            AccessTools.Method(typeof(Tooltip), "setDescription", new[] { typeof(string), typeof(string) }));
        if (AssetManager.tooltips.get(TooltipId) != null) return;
        AssetManager.tooltips.add(new TooltipAsset
        {
            id = TooltipId,
            callback = (tooltip, type, data) =>
            {
                tooltip.setTitle(data.tip_name);
                _setDescription(tooltip, data.tip_description, null);
            }
        });
    }

    internal void Bind(Actor actor, Transform grid, StatusEffectButton prefab)
    {
        Unbind();
        _grid = grid;
        _prefab = prefab;
        Volatile.Write(ref _actor, actor);
        MilitaryCommandService.AppliedTierChanged += OnAppliedTierChanged;
        UpdateIcon();
    }

    internal void Unbind()
    {
        if (Interlocked.Exchange(ref _actor, null) != null)
            MilitaryCommandService.AppliedTierChanged -= OnAppliedTierChanged;
        Interlocked.Exchange(ref _pending, 0);
        _tier = 0;
        if (_icon != null) _icon.gameObject.SetActive(false);
    }

    private void OnDisable() => Unbind();

    private void OnAppliedTierChanged(Actor actor)
    {
        // 可能来自人物并行属性重建，此处只通知主线程。
        if (ReferenceEquals(actor, Volatile.Read(ref _actor))) Volatile.Write(ref _pending, 1);
    }

    private void LateUpdate()
    {
        if (Volatile.Read(ref _pending) == 0) return;
        Interlocked.Exchange(ref _pending, 0);
        UpdateIcon();
    }

    private void UpdateIcon()
    {
        int tier = MilitaryCommandService.GetAppliedTier(_actor);
        if (_tier == tier) return;
        _tier = tier;
        if (tier == 0)
        {
            if (_icon != null) _icon.gameObject.SetActive(false);
            return;
        }

        if (_icon == null) CreateIcon();
        _grid.gameObject.SetActive(true);
        _icon.gameObject.SetActive(true);
        // 已打开的悬停或触屏提示也一同换档。
        if (Tooltip.isShowingFor(_icon.gameObject)) ShowTooltip();
    }

    private void CreateIcon()
    {
        StatusEffectButton clone = Instantiate(_prefab, _grid);
        clone.gameObject.SetActive(false);
        clone.name = "Military command status";
        clone.enabled = false;
        Destroy(clone);
        if (clone.TryGetComponent(out DraggableLayoutElement draggable))
        {
            draggable.enabled = false;
            Destroy(draggable);
        }
        clone.transform.Find("icon").GetComponent<Image>().sprite =
            SpriteTextureLoader.getSprite(TraitIds.ICON_MILITARY_OFFICER);
        _icon = clone.gameObject.AddComponent<MilitaryCommandStatusIcon>();
        _icon.View = this;
    }

    internal void ShowTooltip()
    {
        if (_tier == 0) return;
        MilitaryCommandBonus bonus = MilitaryCommandCore.GetBonus(_tier);
        string title = string.Format(LocalizedTextManager.getText("cn_military_command_status_title"), _tier);
        string description = string.Format(LocalizedTextManager.getText("cn_military_command_status_bonus"),
            Mathf.RoundToInt(100f * bonus.Damage), Mathf.RoundToInt(100f * bonus.Health));
        if (bonus.Speed != 0f)
            description += "\n" + string.Format(LocalizedTextManager.getText("cn_military_command_status_speed"),
                Mathf.RoundToInt(100f * bonus.Speed));
        description += "\n" + LocalizedTextManager.getText("cn_military_command_status_persistent");
        Tooltip.show(_icon.gameObject, TooltipId, new TooltipData { tip_name = title, tip_description = description });
    }
}

internal sealed class MilitaryCommandStatusIcon : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler,
    IPointerClickHandler
{
    internal MilitaryCommandStatusView View;

    public void OnPointerEnter(PointerEventData eventData)
    {
        if (Config.tooltips_active) View.ShowTooltip();
    }

    public void OnPointerClick(PointerEventData eventData) => View.ShowTooltip();
    public void OnPointerExit(PointerEventData eventData) => HideTooltip();
    private void OnDisable() => HideTooltip();

    private void HideTooltip()
    {
        if (Tooltip.isShowingFor(gameObject)) Tooltip.hideTooltipNow();
    }
}

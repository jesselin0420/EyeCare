// EyeCare 護眼 for GNOME Shell (Ubuntu)
//
// 整個螢幕變成深色底、柔和的單色字（綠色或琥珀色），像早期的單色螢幕。
//   - 每個視窗分開判斷：偏亮的視窗（白底文件、網頁）先反轉再上色 → 深底亮字；
//     偏暗或中間的視窗（深色程式、影片、照片）不反轉，亮度直接對應到顏色深淺
//   - 頂端列、Dock、桌布等不反轉，只上色
//   - 亮度可調（預設最亮只到 78%）；判斷有遲滯、切換時慢慢換過去，不會一直閃
//   - Ctrl+Alt+E：快速開關
//
// 上色是在顯示卡上做的（每個視窗多畫一次），一般使用感覺不到變慢。

import Cairo from 'cairo';
import Clutter from 'gi://Clutter';
import GdkPixbuf from 'gi://GdkPixbuf';
import GLib from 'gi://GLib';
import GObject from 'gi://GObject';
import Meta from 'gi://Meta';
import Mtk from 'gi://Mtk';
import Shell from 'gi://Shell';
import St from 'gi://St';

import * as Main from 'resource:///org/gnome/shell/ui/main.js';
import * as PanelMenu from 'resource:///org/gnome/shell/ui/panelMenu.js';
import * as PopupMenu from 'resource:///org/gnome/shell/ui/popupMenu.js';
import {Slider} from 'resource:///org/gnome/shell/ui/slider.js';
import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';

const MODES = [
    ['關閉', null],
    ['綠色', {fg: [0x33, 0xDD, 0x66], bg: [0x0A, 0x10, 0x0A]}],
    ['琥珀色', {fg: [0xFF, 0xB0, 0x00], bg: [0x12, 0x0C, 0x04]}],
];
// 文字反轉：0＝自動（每個視窗看亮度）、1＝全部反轉、2＝都不反轉
const INVERT_MODES = ['自動（建議）', '全部反轉', '都不反轉'];
const MIN_BRIGHT = 0.3;         // 亮度可以調的範圍（最亮的地方到幾 %），預設 78%
const MAX_BRIGHT = 1.0;
const INVERT_ON = 0.58;         // 視窗平均亮度高於這個 → 反轉
const INVERT_OFF = 0.42;        // 低於這個才換回不反轉（中間不動＝遲滯）
const CHECK_MS = 700;           // 多久檢查一次視窗亮度
const CHECKS_PER_TICK = 3;      // 每次最多檢查幾個視窗（視窗很多時輪流檢查）
const FADE_MS = 250;            // 切換反轉時的淡入淡出
const EFFECT_NAME = 'eyecare-tint';
const TOGGLE_KEY = '<Control><Alt>e';   // 快速開關

const TintEffect = GObject.registerClass(
class TintEffect extends Shell.GLSLEffect {
    _init() {
        super._init();
        this._fgLoc = this.get_uniform_location('fg');
        this._bgLoc = this.get_uniform_location('bg');
        this._invLoc = this.get_uniform_location('invert');
    }

    vfunc_build_pipeline() {
        const decl = 'uniform vec3 fg; uniform vec3 bg; uniform float invert;\n';
        // 顏色是預乘 alpha 的，先還原；半透明的地方（陰影、圓角邊）不反轉，免得陰影變成發光
        const code = `
            float a = cogl_color_out.a;
            vec3 c = a > 0.0 ? cogl_color_out.rgb / a : vec3(0.0);
            float l = dot(c, vec3(0.299, 0.587, 0.114));
            float inv = invert * smoothstep(0.85, 1.0, a);
            l = mix(l, 1.0 - l, inv);
            cogl_color_out = vec4(mix(bg, fg, l) * a, a);
        `;
        this.add_glsl_snippet(Shell.SnippetHook.FRAGMENT, decl, code, false);
    }

    // 每次都重新畫，不用暫存的畫面：有延伸螢幕時，暫存的畫面可能只更新到其中一個螢幕的部分，
    // 拖曳視窗時另一個螢幕就會留下殘影
    vfunc_paint(node, paintContext, flags) {
        super.vfunc_paint(node, paintContext, flags | Clutter.EffectPaintFlags.ACTOR_DIRTY);
    }

    setColors({fg, bg}, bright) {
        const k = bright / Math.max(...fg);
        this.set_uniform_float(this._fgLoc, 3, fg.map(c => c * k));
        this.set_uniform_float(this._bgLoc, 3, bg.map(c => c / 255));
        this.queue_repaint();
    }

    setInvert(v) {
        this.set_uniform_float(this._invLoc, 1, [v]);
        this.queue_repaint();
    }
});

// 視窗的平均亮度（0～1）：取視窗裡 3×3 個小方塊縮小後平均。讀不到回傳 null
function windowBrightness(actor, pngPath) {
    const win = actor.meta_window;
    if (!win)
        return null;
    const r = win.get_frame_rect();
    if (r.width < 8 || r.height < 8)
        return null;
    const [ax, ay] = actor.get_position();
    const cell = 16, box = 48;
    const small = new Cairo.ImageSurface(Cairo.Format.RGB24, cell * 3, cell * 3);
    const cr = new Cairo.Context(small);
    let any = false;
    for (let i = 0; i < 3; i++) {
        for (let j = 0; j < 3; j++) {
            const bw = Math.min(box, r.width), bh = Math.min(box, r.height);
            const x = r.x + (r.width - bw) * (i + 0.5) / 3 - ax;
            const y = r.y + (r.height - bh) * (j + 0.5) / 3 - ay;
            const img = actor.get_image(new Mtk.Rectangle({
                x: Math.round(x), y: Math.round(y), width: Math.round(bw), height: Math.round(bh),
            }));
            if (!img)
                continue;
            cr.save();
            cr.translate(i * cell, j * cell);
            cr.scale(cell / img.getWidth(), cell / img.getHeight());
            cr.setSourceSurface(img, 0, 0);
            cr.paint();
            cr.restore();
            any = true;
        }
    }
    cr.$dispose();
    if (!any)
        return null;
    small.writeToPNG(pngPath);
    const pb = GdkPixbuf.Pixbuf.new_from_file(pngPath);
    const px = pb.get_pixels();
    const n = pb.get_n_channels();
    let sum = 0, count = 0;
    for (let k = 0; k + 2 < px.length; k += n) {
        sum += 0.299 * px[k] + 0.587 * px[k + 1] + 0.114 * px[k + 2];
        count++;
    }
    return count ? sum / count / 255 : null;
}

// 全螢幕視窗直接輸出（unredirect）的開關；GNOME 46 和 47 以後的寫法不同
function setUnredirect(on) {
    if (global.compositor?.disable_unredirect)
        on ? global.compositor.enable_unredirect() : global.compositor.disable_unredirect();
    else
        on ? Meta.enable_unredirect_for_display(global.display) : Meta.disable_unredirect_for_display(global.display);
}

// ── 整個螢幕上色 ──
class ScreenTint {
    constructor() {
        this._entries = new Map();      // actor → {effect, isWindow, target, value, destroyId}
        this._signals = [];
        this._colors = null;
        this._invertMode = 0;
        this._queue = [];
        this._checkId = 0;
        this._fadeId = 0;
        this._pngPath = `${GLib.get_user_runtime_dir()}/eyecare-brightness.png`;
    }

    get active() {
        return this._colors !== null;
    }

    set(colors, invertMode, bright) {
        this._invertMode = invertMode;
        this._bright = bright;
        if (!colors) {
            this._disable();
            return;
        }
        const wasActive = this.active;
        this._colors = colors;
        if (!wasActive)
            this._enable();
        for (const [actor, e] of this._entries) {
            e.effect.setColors(colors, bright);
            if (e.isWindow)
                this._decide(actor, e, true);
        }
    }

    _windowContainers() {
        return [global.window_group, global.top_window_group];
    }

    _enable() {
        // 全螢幕的視窗 GNOME 會直接送到螢幕、跳過特效 → 開著的時候關掉這個機制，不然全螢幕就沒上色
        setUnredirect(false);
        this._unredirectOff = true;
        const containers = this._windowContainers();
        // 頂端列、Dock、通知等：只上色不反轉
        for (const child of Main.uiGroup.get_children()) {
            if (!containers.includes(child))
                this._attach(child, false);
        }
        this._watch(Main.uiGroup, child => !containers.includes(child) && this._attach(child, false));
        // 視窗：每個視窗自己判斷要不要反轉；桌布等其他東西只上色
        for (const c of containers) {
            for (const child of c.get_children())
                this._attach(child, child instanceof Meta.WindowActor);
            this._watch(c, child => this._attach(child, child instanceof Meta.WindowActor));
        }
        this._checkId = GLib.timeout_add(GLib.PRIORITY_LOW, CHECK_MS, () => {
            this._checkSome();
            return GLib.SOURCE_CONTINUE;
        });
    }

    _watch(container, onAdd) {
        const id1 = container.connect('child-added', (_c, child) => onAdd(child));
        const id2 = container.connect('child-removed', (_c, child) => this._detach(child));
        this._signals.push([container, id1], [container, id2]);
    }

    _attach(actor, isWindow) {
        if (this._entries.has(actor) || !this._colors)
            return;
        const effect = new TintEffect();
        effect.setColors(this._colors, this._bright);
        effect.setInvert(0);
        actor.add_effect_with_name(EFFECT_NAME, effect);
        const e = {effect, isWindow, target: 0, value: 0};
        e.destroyId = actor.connect('destroy', () => this._entries.delete(actor));
        this._entries.set(actor, e);
        if (isWindow) {
            // 新視窗內容可能還沒畫好：等一下再判斷
            GLib.timeout_add(GLib.PRIORITY_LOW, 150, () => {
                const cur = this._entries.get(actor);
                if (cur)
                    this._decide(actor, cur, true);
                return GLib.SOURCE_REMOVE;
            });
        }
    }

    _detach(actor) {
        const e = this._entries.get(actor);
        if (!e)
            return;
        this._entries.delete(actor);
        actor.disconnect(e.destroyId);
        actor.remove_effect(e.effect);
    }

    _disable() {
        if (this._unredirectOff) {
            setUnredirect(true);
            this._unredirectOff = false;
        }
        if (this._checkId) {
            GLib.source_remove(this._checkId);
            this._checkId = 0;
        }
        if (this._fadeId) {
            GLib.source_remove(this._fadeId);
            this._fadeId = 0;
        }
        for (const [c, id] of this._signals)
            c.disconnect(id);
        this._signals = [];
        for (const actor of [...this._entries.keys()])
            this._detach(actor);
        this._queue = [];
        this._colors = null;
        try {
            GLib.unlink(this._pngPath);
        } catch (e) {}
    }

    // 輪流檢查視窗亮度
    _checkSome() {
        if (this._queue.length === 0)
            this._queue = [...this._entries.keys()].filter(a => this._entries.get(a).isWindow);
        for (let i = 0; i < CHECKS_PER_TICK && this._queue.length > 0; i++) {
            const actor = this._queue.shift();
            const e = this._entries.get(actor);
            if (e)
                this._decide(actor, e, false);
        }
    }

    _decide(actor, e, immediate) {
        if (this._invertMode === 1) {
            e.target = 1;
        } else if (this._invertMode === 2) {
            e.target = 0;
        } else {
            if (!actor.visible || actor.meta_window?.minimized)
                return;
            let b = null;
            try {
                b = windowBrightness(actor, this._pngPath);
            } catch (err) {
                b = null;
            }
            if (b === null)
                return;
            if (b > INVERT_ON)
                e.target = 1;
            else if (b < INVERT_OFF)
                e.target = 0;
        }
        if (immediate) {
            e.value = e.target;
            e.effect.setInvert(e.value);
        } else if (e.value !== e.target) {
            this._startFade();
        }
    }

    _startFade() {
        if (this._fadeId)
            return;
        const stepMs = 30;
        this._fadeId = GLib.timeout_add(GLib.PRIORITY_DEFAULT, stepMs, () => {
            let moving = false;
            const step = stepMs / FADE_MS;
            for (const e of this._entries.values()) {
                if (e.value === e.target)
                    continue;
                e.value = e.value < e.target ? Math.min(e.target, e.value + step) : Math.max(e.target, e.value - step);
                e.effect.setInvert(e.value);
                moving = true;
            }
            if (!moving) {
                this._fadeId = 0;
                return GLib.SOURCE_REMOVE;
            }
            return GLib.SOURCE_CONTINUE;
        });
    }

    destroy() {
        this._disable();
    }
}

// ── 頂端列的圖示和選單 ──
const EyeCareIndicator = GObject.registerClass(
class EyeCareIndicator extends PanelMenu.Button {
    _init(settings) {
        super._init(0.0, 'EyeCare');
        this._settings = settings;
        this._icon = new St.Icon({icon_name: 'view-reveal-symbolic', style_class: 'system-status-icon'});
        this.add_child(this._icon);
        this.menu.box.style = 'font-size: 1.25em;';

        this._modeItems = MODES.map(([name], i) => {
            const item = new PopupMenu.PopupMenuItem(name);
            item.connect('activate', () => settings.set_uint('mode', i));
            this.menu.addMenuItem(item);
            return item;
        });
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        this._invSub = new PopupMenu.PopupSubMenuMenuItem('文字反轉');
        this._invItems = INVERT_MODES.map((name, i) => {
            const item = new PopupMenu.PopupMenuItem(name);
            item.style = 'padding-left: 2.5em;';
            item.connect('activate', () => settings.set_uint('invert-mode', i));
            this._invSub.menu.addMenuItem(item);
            return item;
        });
        this.menu.addMenuItem(this._invSub);

        // 亮度滑桿
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        this._brightLabel = new PopupMenu.PopupMenuItem('', {reactive: false});
        this.menu.addMenuItem(this._brightLabel);
        const sliderItem = new PopupMenu.PopupBaseMenuItem({activate: false});
        this._slider = new Slider(0);
        this._slider.x_expand = true;
        this._slider.accessible_name = '亮度';
        sliderItem.add_child(this._slider);
        this.menu.addMenuItem(sliderItem);
        this._sliderId = this._slider.connect('notify::value', () => {
            const v = MIN_BRIGHT + this._slider.value * (MAX_BRIGHT - MIN_BRIGHT);
            this._settings.set_double('brightness', Math.round(v * 100) / 100);
        });
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        this.menu.addMenuItem(new PopupMenu.PopupMenuItem('快速開關：Ctrl+Alt+E', {reactive: false}));

        this._changedId = settings.connect('changed', () => this._refresh());
        this._refresh();
    }

    _refresh() {
        const mode = this._settings.get_uint('mode');
        const bright = this._settings.get_double('brightness');
        this._brightLabel.label.text = `亮度：${Math.round(bright * 100)}%`;
        const sv = (bright - MIN_BRIGHT) / (MAX_BRIGHT - MIN_BRIGHT);
        if (Math.abs(this._slider.value - sv) > 0.005) {
            this._slider.block_signal_handler(this._sliderId);
            this._slider.value = Math.min(1, Math.max(0, sv));
            this._slider.unblock_signal_handler(this._sliderId);
        }
        const inv = this._settings.get_uint('invert-mode');
        this._modeItems.forEach((it, i) => it.setOrnament(i === mode ? PopupMenu.Ornament.DOT : PopupMenu.Ornament.NO_DOT));
        this._invItems.forEach((it, i) => it.setOrnament(i === inv ? PopupMenu.Ornament.DOT : PopupMenu.Ornament.NO_DOT));
        this._invSub.label.text = `文字反轉：${INVERT_MODES[inv] ?? ''}`;
        // 圖示：開著的時候用那個顏色
        const colors = MODES[mode]?.[1];
        this._icon.style = colors ? `color: rgb(${colors.fg.join(',')});` : '';
    }

    destroy() {
        this._settings.disconnect(this._changedId);
        super.destroy();
    }
});

export default class EyeCareExtension extends Extension {
    enable() {
        this._settings = this.getSettings();
        this._tint = new ScreenTint();
        this._indicator = new EyeCareIndicator(this._settings);
        Main.panel.addToStatusArea(this.uuid, this._indicator);
        this._apply();
        this._changedId = this._settings.connect('changed', (_s, key) => {
            if (key === 'mode' || key === 'invert-mode' || key === 'brightness')
                this._apply();
        });

        // Ctrl+Alt+E 快速開關
        this._accel = global.display.grab_accelerator(TOGGLE_KEY, Meta.KeyBindingFlags.NONE);
        if (this._accel) {
            Main.wm.allowKeybinding(Meta.external_binding_name_for_action(this._accel),
                Shell.ActionMode.NORMAL | Shell.ActionMode.OVERVIEW | Shell.ActionMode.POPUP);
        }
        this._accelId = global.display.connect('accelerator-activated', (_d, action) => {
            if (action === this._accel)
                this._toggle();
        });
    }

    _apply() {
        const mode = this._settings.get_uint('mode');
        if (mode !== 0 && this._settings.get_uint('last-mode') !== mode)
            this._settings.set_uint('last-mode', mode);     // 記住，Ctrl+Alt+E 打開時用這個顏色
        const bright = Math.min(MAX_BRIGHT, Math.max(MIN_BRIGHT, this._settings.get_double('brightness')));
        this._tint.set(MODES[mode]?.[1] ?? null, this._settings.get_uint('invert-mode'), bright);
    }

    _toggle() {
        const mode = this._settings.get_uint('mode');
        this._settings.set_uint('mode', mode !== 0 ? 0 : Math.max(1, this._settings.get_uint('last-mode')));
    }

    disable() {
        global.display.disconnect(this._accelId);
        if (this._accel) {
            Main.wm.allowKeybinding(Meta.external_binding_name_for_action(this._accel), Shell.ActionMode.NONE);
            global.display.ungrab_accelerator(this._accel);
            this._accel = 0;
        }
        this._settings.disconnect(this._changedId);
        this._tint.destroy();
        this._tint = null;
        this._indicator.destroy();
        this._indicator = null;
        this._settings = null;
    }
}

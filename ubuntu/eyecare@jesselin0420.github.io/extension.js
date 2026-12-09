// EyeCare 護眼 for GNOME Shell (Ubuntu)
//
// 整個螢幕變成深色底、柔和的單色字（綠色或琥珀色），像早期的單色螢幕。
//   - 自動反轉是「一塊一塊」看的：每個點看它周圍一小塊的亮度，
//     大片白色的地方（白底文件、網頁）先反轉再上色 → 深底亮字；
//     深色或中間亮度的地方（深色程式、照片、影片）不反轉，亮度直接對應到顏色深淺
//   - 不用定時去量視窗亮度，所以不會整個視窗突然對調、一閃一閃
//   - 頂端列、Dock、桌布等不反轉，只上色
//   - 亮度可調（預設最亮只到 78%）
//   - Ctrl+Alt+E：快速開關
//
// 上色是在顯示卡上做的（每個視窗多畫一次），一般使用感覺不到變慢。

import Clutter from 'gi://Clutter';
import GObject from 'gi://GObject';
import Meta from 'gi://Meta';
import Shell from 'gi://Shell';
import St from 'gi://St';

import * as Main from 'resource:///org/gnome/shell/ui/main.js';
import * as PanelMenu from 'resource:///org/gnome/shell/ui/panelMenu.js';
import * as PopupMenu from 'resource:///org/gnome/shell/ui/popupMenu.js';
import {Slider} from 'resource:///org/gnome/shell/ui/slider.js';
import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';

// 內建顏色（固定不動）；自訂顏色接在後面，存在設定 custom-colors 裡，每個是「名稱|#字色|#底色」
const BUILTIN_MODES = [
    ['關閉', null],
    ['綠色', {fg: [0x33, 0xDD, 0x66], bg: [0x0A, 0x10, 0x0A]}],
    ['琥珀色', {fg: [0xFF, 0xB0, 0x00], bg: [0x12, 0x0C, 0x04]}],
];

function parseHex(hex) {
    const m = /^#?([0-9a-f]{6})$/i.exec((hex ?? '').trim());
    if (!m)
        return null;
    const v = parseInt(m[1], 16);
    return [(v >> 16) & 255, (v >> 8) & 255, v & 255];
}

// 所有顏色：[名稱, {fg, bg} 或 null]
function getModes(settings) {
    const modes = [...BUILTIN_MODES];
    for (const entry of settings.get_strv('custom-colors')) {
        const [name, fgHex, bgHex] = entry.split('|');
        const fg = parseHex(fgHex), bg = parseHex(bgHex);
        if (fg && bg && Math.max(...fg) > 0)
            modes.push([name || '自訂', {fg, bg}]);
    }
    return modes;
}
// 文字反轉：0＝自動（大片白色的區塊才反轉）、1＝全部反轉、2＝都不反轉
const INVERT_MODES = ['自動（建議）', '全部反轉', '都不反轉'];
const MIN_BRIGHT = 0.3;         // 亮度可以調的範圍（最亮的地方到幾 %），預設 78%
const MAX_BRIGHT = 1.0;
// 自動反轉：周圍平均亮度從 LOCAL_LO 到 LOCAL_HI 之間，慢慢從「不反轉」變成「反轉」
const LOCAL_LO = 0.58;
const LOCAL_HI = 0.68;
const LOCAL_RADIUS = [5, 11, 18, 26, 36];   // 看周圍多大一塊（像素）：五圈，每圈 12 個點
const EFFECT_NAME = 'eyecare-tint';
const TOGGLE_KEY = '<Control><Alt>e';   // 快速開關

function ringSamples() {
    // 產生著色器裡取樣周圍點的程式碼；每圈錯開角度，免得出現花紋
    let code = '';
    LOCAL_RADIUS.forEach((r, ri) => {
        for (let i = 0; i < 12; i++) {
            const ang = (i + ri * 0.37) * Math.PI / 6;
            const dx = (Math.cos(ang) * r).toFixed(2), dy = (Math.sin(ang) * r).toFixed(2);
            code += `t = texture2D(cogl_sampler0, uv + vec2(${dx}, ${dy}) * px); s += dot(t.rgb, W); n += t.a;\n`;
        }
    });
    return code;
}

const TintEffect = GObject.registerClass(
class TintEffect extends Shell.GLSLEffect {
    _init() {
        super._init();
        this._fgLoc = this.get_uniform_location('fg');
        this._bgLoc = this.get_uniform_location('bg');
        this._invLoc = this.get_uniform_location('invert');
        this._localLoc = this.get_uniform_location('local');
        this._pxLoc = this.get_uniform_location('px');
        this._texSize = [0, 0];
    }

    vfunc_build_pipeline() {
        const decl = 'uniform vec3 fg; uniform vec3 bg; uniform float invert; uniform float local; uniform vec2 px;\n';
        // 顏色是預乘 alpha 的，先還原；半透明的地方（陰影、圓角邊）不反轉，免得陰影變成發光
        const code = `
            const vec3 W = vec3(0.299, 0.587, 0.114);
            float a = cogl_color_out.a;
            vec3 c = a > 0.0 ? cogl_color_out.rgb / a : vec3(0.0);
            float l = dot(c, W);
            float inv = invert;
            if (local > 0.5) {
                vec2 uv = cogl_tex_coord_in[0].st;
                vec4 t = texture2D(cogl_sampler0, uv);
                float s = dot(t.rgb, W), n = t.a;
                ${ringSamples()}
                float m = n > 0.0 ? s / n : 0.0;
                inv = smoothstep(${LOCAL_LO.toFixed(3)}, ${LOCAL_HI.toFixed(3)}, m);
            }
            inv *= smoothstep(0.85, 1.0, a);
            l = mix(l, 1.0 - l, inv);
            cogl_color_out = vec4(mix(bg, fg, l) * a, a);
        `;
        this.add_glsl_snippet(Shell.SnippetHook.FRAGMENT, decl, code, false);
    }

    // 每次都重新畫，不用暫存的畫面：有延伸螢幕時，暫存的畫面可能只更新到其中一個螢幕的部分，
    // 拖曳視窗時另一個螢幕就會留下殘影
    vfunc_paint(node, paintContext, flags) {
        this._updatePixelSize();
        super.vfunc_paint(node, paintContext, flags | Clutter.EffectPaintFlags.ACTOR_DIRTY);
    }

    // 取樣周圍的點要知道一個像素在貼圖座標裡多大
    _updatePixelSize() {
        let w = 0, h = 0;
        try {
            const tex = this.get_texture();
            if (tex) {
                w = tex.get_width();
                h = tex.get_height();
            }
        } catch (e) {}
        if (!w || !h) {
            const actor = this.get_actor();
            if (!actor)
                return;
            [w, h] = actor.get_size();
        }
        if (w < 1 || h < 1 || (w === this._texSize[0] && h === this._texSize[1]))
            return;
        this._texSize = [w, h];
        this.set_uniform_float(this._pxLoc, 2, [1 / w, 1 / h]);
    }

    setColors({fg, bg}, bright) {
        const k = bright / Math.max(...fg);
        this.set_uniform_float(this._fgLoc, 3, fg.map(c => c * k));
        this.set_uniform_float(this._bgLoc, 3, bg.map(c => c / 255));
        this.queue_repaint();
    }

    // how：'auto'（大片白色才反轉）、'all'（全部反轉）、'none'（不反轉）
    setInvert(how) {
        this.set_uniform_float(this._invLoc, 1, [how === 'all' ? 1 : 0]);
        this.set_uniform_float(this._localLoc, 1, [how === 'auto' ? 1 : 0]);
        this.queue_repaint();
    }
});

// 全螢幕視窗直接輸出（unredirect）的開關；GNOME 46 和 47 以後的寫法不同
function setUnredirect(on) {
    if (global.compositor?.disable_unredirect)
        on ? global.compositor.enable_unredirect() : global.compositor.disable_unredirect();
    else
        on ? Meta.enable_unredirect_for_display(global.display) : Meta.disable_unredirect_for_display(global.display);
}

// 一般的程式視窗才照設定反轉；桌面圖示那層（DING，標題是「Desktop Icons 1」之類）只上色
function isAppWindow(actor) {
    const win = actor.meta_window;
    return !!win && win.get_window_type() !== Meta.WindowType.DESKTOP &&
        !(win.get_title() ?? '').startsWith('Desktop Icons ');
}

// ── 整個螢幕上色 ──
class ScreenTint {
    constructor() {
        this._entries = new Map();      // actor → {effect, isWindow, destroyId, win, titleId}
        this._signals = [];
        this._colors = null;
        this._invertMode = 0;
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
            e.effect.setInvert(this._invertFor(actor, e));
        }
    }

    // 視窗照設定反轉；頂端列、Dock、桌布等只上色
    _invertFor(actor, e) {
        if (!e.isWindow || !isAppWindow(actor))
            return 'none';
        return ['auto', 'all', 'none'][this._invertMode] ?? 'auto';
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
        // 視窗：照設定反轉；桌布等其他東西只上色
        for (const c of containers) {
            for (const child of c.get_children())
                this._attach(child, child instanceof Meta.WindowActor);
            this._watch(c, child => this._attach(child, child instanceof Meta.WindowActor));
        }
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
        const e = {effect, isWindow};
        effect.setColors(this._colors, this._bright);
        effect.setInvert(this._invertFor(actor, e));
        actor.add_effect_with_name(EFFECT_NAME, effect);
        e.destroyId = actor.connect('destroy', () => this._entries.delete(actor));
        // 視窗標題可能晚一點才設定（桌面圖示那層靠標題認）
        if (isWindow && actor.meta_window) {
            e.win = actor.meta_window;
            e.titleId = e.win.connect('notify::title', () => effect.setInvert(this._invertFor(actor, e)));
        }
        this._entries.set(actor, e);
    }

    _detach(actor) {
        const e = this._entries.get(actor);
        if (!e)
            return;
        this._entries.delete(actor);
        actor.disconnect(e.destroyId);
        if (e.titleId)
            e.win.disconnect(e.titleId);
        actor.remove_effect(e.effect);
    }

    _disable() {
        if (this._unredirectOff) {
            setUnredirect(true);
            this._unredirectOff = false;
        }
        for (const [c, id] of this._signals)
            c.disconnect(id);
        this._signals = [];
        for (const actor of [...this._entries.keys()])
            this._detach(actor);
        this._colors = null;
    }

    destroy() {
        this._disable();
    }
}

// ── 頂端列的圖示和選單 ──
const EyeCareIndicator = GObject.registerClass(
class EyeCareIndicator extends PanelMenu.Button {
    _init(settings, openPrefs) {
        super._init(0.0, 'EyeCare');
        this._settings = settings;
        this._icon = new St.Icon({icon_name: 'view-reveal-symbolic', style_class: 'system-status-icon'});
        this.add_child(this._icon);
        this.menu.box.style = 'font-size: 1.25em;';

        // 顏色清單（自訂顏色改了會重新產生）
        this._modeSection = new PopupMenu.PopupMenuSection();
        this.menu.addMenuItem(this._modeSection);
        this._modeItems = [];
        this._modeKey = '';
        const prefsItem = new PopupMenu.PopupMenuItem('自訂顏色…');
        prefsItem.connect('activate', () => openPrefs());
        this.menu.addMenuItem(prefsItem);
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

    _rebuildModes(modes) {
        const key = JSON.stringify(modes);
        if (key === this._modeKey)
            return;
        this._modeKey = key;
        this._modeSection.removeAll();
        this._modeItems = modes.map(([name, colors], i) => {
            const item = new PopupMenu.PopupMenuItem(name);
            if (colors) {
                // 名稱前面放一個小色塊：底色上畫字色
                const swatch = new St.Label({
                    text: '字',
                    style: `background-color: rgb(${colors.bg.join(',')}); color: rgb(${colors.fg.join(',')});` +
                        'padding: 0 0.4em; border-radius: 0.3em; font-weight: bold;',
                });
                item.insert_child_at_index(swatch, 1);
            }
            item.connect('activate', () => this._settings.set_uint('mode', i));
            this._modeSection.addMenuItem(item);
            return item;
        });
    }

    _refresh() {
        const modes = getModes(this._settings);
        this._rebuildModes(modes);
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
        const colors = modes[mode]?.[1];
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
        this._indicator = new EyeCareIndicator(this._settings, () => this.openPreferences());
        Main.panel.addToStatusArea(this.uuid, this._indicator);
        this._apply();
        this._changedId = this._settings.connect('changed', (_s, key) => {
            if (key === 'mode' || key === 'invert-mode' || key === 'brightness' || key === 'custom-colors')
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
        const modes = getModes(this._settings);
        if (mode >= modes.length) {
            // 正在用的自訂顏色被刪掉了 → 改用綠色
            this._settings.set_uint('mode', 1);
            return;
        }
        this._tint.set(modes[mode][1], this._settings.get_uint('invert-mode'), bright);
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

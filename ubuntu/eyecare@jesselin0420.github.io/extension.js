// EyeCare 護眼 for GNOME Shell (Ubuntu)
//
// 整個螢幕變成深色底、柔和的單色字（綠色或琥珀色），像早期的單色螢幕。
//   - 自動反轉是「一塊一塊」看的：每個點看它周圍一小塊的亮度，
//     大片白色的地方（白底文件、網頁）先反轉再上色 → 深底亮字；
//     深色或中間亮度的地方（深色程式、照片、影片）不反轉，亮度直接對應到顏色深淺
//   - 不用定時去量視窗亮度，所以不會整個視窗突然對調、一閃一閃
//   - 頂端列、Dock、桌布等不反轉，只上色
//   - 亮度可調（預設最亮只到 78%）；對比可調（50%～200%，預設 100%＝原本）
//   - Ctrl+Alt+E：快速開關
//   - Ctrl+Alt+R：用滑鼠拉一個方塊，方塊裡恢復原本的彩色（看照片用）
//     Ctrl+Alt+I：拉一個方塊，方塊裡一定反轉成深底亮字
//     方塊跟著視窗走，點一下已選的方塊就拿掉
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
const MIN_CONTRAST = 0.5;       // 對比：1＝原本
const MAX_CONTRAST = 2.0;
// 自動反轉：周圍平均亮度從 LOCAL_LO 到 LOCAL_HI 之間，慢慢從「不反轉」變成「反轉」
const LOCAL_LO = 0.58;
const LOCAL_HI = 0.68;
const LOCAL_RADIUS = [5, 11, 18, 26, 36];   // 看周圍多大一塊（像素）：五圈，每圈 12 個點
const EFFECT_NAME = 'eyecare-tint';
const TOGGLE_KEY = '<Control><Alt>e';   // 快速開關
const COLOR_KEY = '<Control><Alt>r';    // 框選：恢復彩色
const INVERT_KEY = '<Control><Alt>i';   // 框選：反轉
const REGION_KINDS = {
    color: {name: '恢復彩色', hint: '拉一個方塊：裡面恢復原本的彩色'},
    invert: {name: '反轉', hint: '拉一個方塊：裡面反轉成深底亮字'},
};
const MAX_REGIONS = 8;                  // 每個視窗最多幾個區塊（著色器裡的陣列大小）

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
        this._rectsLoc = this.get_uniform_location('rects');
        this._nrectLoc = this.get_uniform_location('nrect');
        this._kindsLoc = this.get_uniform_location('kinds');
        this._contrastLoc = this.get_uniform_location('contrast');
        this._texSize = [0, 0];
        this._nrect = 0;
        this.regionSource = null;   // () => [{x,y,w,h,kind}]，視窗內的座標
        this.set_uniform_float(this._nrectLoc, 1, [0]);
    }

    vfunc_build_pipeline() {
        const decl = 'uniform vec3 fg; uniform vec3 bg; uniform float invert; uniform float local; uniform vec2 px;\n' +
            'uniform float contrast;\n' +
            `uniform vec4 rects[${MAX_REGIONS}]; uniform float kinds[${MAX_REGIONS}]; uniform float nrect;\n`;
        // 顏色是預乘 alpha 的，先還原；半透明的地方（陰影、圓角邊）不反轉，免得陰影變成發光
        const code = `
            const vec3 W = vec3(0.299, 0.587, 0.114);
            vec4 orig = cogl_color_out;
            float keep = 0.0;   // 1＝恢復彩色的區塊：不上色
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
            // 使用者框的區塊（後面框的優先）：kinds 0＝恢復彩色，1＝反轉
            if (nrect > 0.5) {
                vec2 q = cogl_tex_coord_in[0].st;
                for (int i = ${MAX_REGIONS - 1}; i >= 0; i--) {
                    if (float(i) < nrect && q.x >= rects[i].x && q.y >= rects[i].y &&
                        q.x < rects[i].z && q.y < rects[i].w) {
                        if (kinds[i] < 0.5)
                            keep = 1.0;
                        else
                            inv = 1.0;
                        break;
                    }
                }
            }
            inv *= smoothstep(0.85, 1.0, a);
            l = mix(l, 1.0 - l, inv);
            l = clamp((l - 0.5) * contrast + 0.5, 0.0, 1.0);   // 對比：以中間亮度為準拉開或收攏
            cogl_color_out = keep > 0.5 ? orig : vec4(mix(bg, fg, l) * a, a);
        `;
        this.add_glsl_snippet(Shell.SnippetHook.FRAGMENT, decl, code, false);
    }

    // 每次都重新畫，不用暫存的畫面：有延伸螢幕時，暫存的畫面可能只更新到其中一個螢幕的部分，
    // 拖曳視窗時另一個螢幕就會留下殘影
    vfunc_paint(node, paintContext, flags) {
        this._updatePixelSize();
        this._updateRegions();
        super.vfunc_paint(node, paintContext, flags | Clutter.EffectPaintFlags.ACTOR_DIRTY);
    }

    // 區塊（視窗內座標）換成貼圖座標。特效的暫存畫面是 paint box 往外擴：
    // 跟 Clutter 的 _clutter_actor_box_enlarge_for_effects 一樣（右下角 +0.75 取整，寬高 +3）
    _updateRegions() {
        const list = this.regionSource?.() ?? [];
        const actor = this.get_actor();
        let n = 0;
        const vals = new Array(MAX_REGIONS * 4).fill(0);
        const kinds = new Array(MAX_REGIONS).fill(0);
        if (list.length && actor) {
            const [ok, box] = actor.get_paint_box();
            if (ok) {
                const bw = Math.round(box.x2 - box.x1) + 3, bh = Math.round(box.y2 - box.y1) + 3;
                const bx = Math.ceil(box.x2 + 0.75) - bw, by = Math.ceil(box.y2 + 0.75) - bh;
                const [ax, ay] = actor.get_transformed_position();
                for (const r of list.slice(0, MAX_REGIONS)) {
                    vals[n * 4] = (ax + r.x - bx) / bw;
                    vals[n * 4 + 1] = (ay + r.y - by) / bh;
                    vals[n * 4 + 2] = (ax + r.x + r.w - bx) / bw;
                    vals[n * 4 + 3] = (ay + r.y + r.h - by) / bh;
                    kinds[n] = r.kind === 'invert' ? 1 : 0;
                    n++;
                }
            }
        }
        if (n === 0 && this._nrect === 0)
            return;
        this.set_uniform_float(this._rectsLoc, 4, vals);
        this.set_uniform_float(this._kindsLoc, 1, kinds);
        this.set_uniform_float(this._nrectLoc, 1, [n]);
        this._nrect = n;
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

    setColors({fg, bg}, bright, contrast) {
        const k = bright / Math.max(...fg);
        this.set_uniform_float(this._fgLoc, 3, fg.map(c => c * k));
        this.set_uniform_float(this._bgLoc, 3, bg.map(c => c / 255));
        this.set_uniform_float(this._contrastLoc, 1, [contrast]);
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
        this._regions = new Map();      // MetaWindow → {list: [{x,y,w,h}], unmanagedId}
    }

    get active() {
        return this._colors !== null;
    }

    set(colors, invertMode, bright, contrast) {
        this._invertMode = invertMode;
        this._bright = bright;
        this._contrast = contrast;
        if (!colors) {
            this._disable();
            return;
        }
        const wasActive = this.active;
        this._colors = colors;
        if (!wasActive)
            this._enable();
        for (const [actor, e] of this._entries) {
            e.effect.setColors(colors, bright, contrast);
            e.effect.setInvert(this._invertFor(actor, e));
        }
    }

    // 視窗照設定反轉；GNOME 自己的介面（頂端列、通知、行事曆、選單、總覽）自動判斷，
    // 淺色主題的白底選單也會反轉，本來就深色的頂端列不變；桌布、桌面圖示只上色
    _invertFor(actor, e) {
        const mode = ['auto', 'all', 'none'][this._invertMode] ?? 'auto';
        if (e.isWindow && isAppWindow(actor))
            return mode;
        if (e.isShellUi && mode !== 'none')
            return 'auto';
        return 'none';
    }

    _windowContainers() {
        return [global.window_group, global.top_window_group];
    }

    _enable() {
        // 全螢幕的視窗 GNOME 會直接送到螢幕、跳過特效 → 開著的時候關掉這個機制，不然全螢幕就沒上色
        setUnredirect(false);
        this._unredirectOff = true;
        const containers = this._windowContainers();
        // 頂端列、Dock、通知、行事曆、選單等：自動判斷（大片白色才反轉）
        for (const child of Main.uiGroup.get_children()) {
            if (!containers.includes(child))
                this._attach(child, false, true);
        }
        this._watch(Main.uiGroup, child => !containers.includes(child) && this._attach(child, false, true));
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

    _attach(actor, isWindow, isShellUi = false) {
        if (this._entries.has(actor) || !this._colors)
            return;
        const effect = new TintEffect();
        const e = {effect, isWindow, isShellUi};
        effect.setColors(this._colors, this._bright, this._contrast);
        effect.setInvert(this._invertFor(actor, e));
        if (isWindow && actor.meta_window) {
            const win = actor.meta_window;
            effect.regionSource = () => this._regions.get(win)?.list ?? [];
        }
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

    // ── 使用者選的區塊（跟著視窗走） ──

    // 點 (x, y) 底下最上層的一般程式視窗
    windowAt(x, y) {
        const ws = global.workspace_manager.get_active_workspace();
        const actors = global.get_window_actors().slice().reverse();
        for (const a of actors) {
            const w = a.meta_window;
            if (!w || !a.visible || w.minimized || !isAppWindow(a) || !w.located_on_workspace(ws))
                continue;
            const f = w.get_frame_rect();
            if (x >= f.x && y >= f.y && x < f.x + f.width && y < f.y + f.height)
                return a;
        }
        return null;
    }

    // 螢幕上的方塊 → 記在那個視窗上；回傳 false 表示底下沒有視窗或區塊太多
    addRegion(x, y, w, h, kind) {
        const actor = this.windowAt(x + w / 2, y + h / 2);
        if (!actor)
            return false;
        const win = actor.meta_window;
        let r = this._regions.get(win);
        if (!r) {
            r = {list: [], unmanagedId: win.connect('unmanaged', () => this._dropWindow(win))};
            this._regions.set(win, r);
        }
        if (r.list.length >= MAX_REGIONS)
            return false;
        const [ax, ay] = actor.get_transformed_position();
        r.list.push({x: Math.round(x - ax), y: Math.round(y - ay), w: Math.round(w), h: Math.round(h), kind});
        this._repaint();
        return true;
    }

    // 點一下已經選的區塊 → 拿掉；回傳有沒有拿掉
    removeRegionAt(x, y) {
        const actor = this.windowAt(x, y);
        const r = actor && this._regions.get(actor.meta_window);
        if (!r)
            return false;
        const [ax, ay] = actor.get_transformed_position();
        const i = r.list.findLastIndex(q => x >= ax + q.x && y >= ay + q.y &&
            x < ax + q.x + q.w && y < ay + q.y + q.h);
        if (i < 0)
            return false;
        r.list.splice(i, 1);
        if (!r.list.length)
            this._dropWindow(actor.meta_window);
        this._repaint();
        return true;
    }

    clearRegions() {
        for (const win of [...this._regions.keys()])
            this._dropWindow(win);
        this._repaint();
    }

    get regionCount() {
        let n = 0;
        for (const r of this._regions.values())
            n += r.list.length;
        return n;
    }

    _dropWindow(win) {
        const r = this._regions.get(win);
        if (!r)
            return;
        this._regions.delete(win);
        win.disconnect(r.unmanagedId);
    }

    _repaint() {
        for (const e of this._entries.values())
            e.effect.queue_repaint();
    }

    destroy() {
        this.clearRegions();
        this._disable();
    }
}

// ── Ctrl+Alt+R / Ctrl+Alt+I：用滑鼠拉一個方塊（點一下已有的區塊＝拿掉，Esc＝取消） ──
class RegionPicker {
    constructor(onDone) {
        this._onDone = onDone;    // (rect | null, clickPoint | null, kind)
    }

    get active() {
        return !!this._actor;
    }

    start(kind) {
        if (this._actor)
            return;
        this._kind = kind;
        this._actor = new St.Widget({
            reactive: true, x: 0, y: 0, width: global.stage.width, height: global.stage.height,
            style: 'background-color: rgba(0, 0, 0, 0.18);',
        });
        this._box = new St.Widget({
            visible: false,
            style: 'border: 2px solid rgb(255, 200, 0); background-color: rgba(255, 200, 0, 0.15);',
        });
        this._hint = new St.Label({
            text: `${REGION_KINDS[kind].hint}　點一下已選的區塊：拿掉　Esc：取消`,
            style: 'background-color: rgba(0,0,0,0.8); color: white; padding: 0.6em 1.2em; ' +
                'border-radius: 0.6em; font-size: 1.3em;',
        });
        this._actor.add_child(this._box);
        this._actor.add_child(this._hint);
        Main.uiGroup.add_child(this._actor);
        const mon = Main.layoutManager.primaryMonitor;
        this._hint.set_position(Math.round(mon.x + (mon.width - this._hint.width) / 2), mon.y + 60);

        this._grab = Main.pushModal(this._actor);
        if (this._grab.get_seat_state() !== Clutter.GrabState.ALL) {
            this._finish(null, null);
            return;
        }
        global.display.set_cursor(Meta.Cursor.CROSSHAIR);
        this._start = null;
        this._actor.connect('button-press-event', (_a, ev) => {
            if (ev.get_button() !== 1)
                return Clutter.EVENT_STOP;
            this._start = ev.get_coords();
            return Clutter.EVENT_STOP;
        });
        this._actor.connect('motion-event', (_a, ev) => {
            if (this._start) {
                const r = this._rect(ev.get_coords());
                this._box.set_position(r.x, r.y);
                this._box.set_size(Math.max(r.w, 1), Math.max(r.h, 1));
                this._box.show();
            }
            return Clutter.EVENT_STOP;
        });
        this._actor.connect('button-release-event', (_a, ev) => {
            if (!this._start || ev.get_button() !== 1)
                return Clutter.EVENT_STOP;
            const end = ev.get_coords();
            const r = this._rect(end);
            if (r.w < 6 && r.h < 6)
                this._finish(null, end);
            else
                this._finish(r, null);
            return Clutter.EVENT_STOP;
        });
        this._actor.connect('key-press-event', (_a, ev) => {
            if (ev.get_key_symbol() === Clutter.KEY_Escape)
                this._finish(null, null);
            return Clutter.EVENT_STOP;
        });
    }

    _rect([x, y]) {
        const [sx, sy] = this._start;
        return {x: Math.min(sx, x), y: Math.min(sy, y), w: Math.abs(x - sx), h: Math.abs(y - sy)};
    }

    _finish(rect, click) {
        if (!this._actor)
            return;
        if (this._grab) {
            Main.popModal(this._grab);
            this._grab = null;
        }
        global.display.set_cursor(Meta.Cursor.DEFAULT);
        this._actor.destroy();
        this._actor = null;
        this._onDone(rect, click, this._kind);
    }

    destroy() {
        this._finish(null, null);
    }
}

// ── 頂端列的圖示和選單 ──
const EyeCareIndicator = GObject.registerClass(
class EyeCareIndicator extends PanelMenu.Button {
    _init(settings, openPrefs, pickRegion, clearRegions) {   // pickRegion(kind)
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

        // 對比滑桿
        this._contrastLabel = new PopupMenu.PopupMenuItem('', {reactive: false});
        this.menu.addMenuItem(this._contrastLabel);
        const contrastItem = new PopupMenu.PopupBaseMenuItem({activate: false});
        this._contrastSlider = new Slider(0);
        this._contrastSlider.x_expand = true;
        this._contrastSlider.accessible_name = '對比';
        contrastItem.add_child(this._contrastSlider);
        this.menu.addMenuItem(contrastItem);
        this._contrastId = this._contrastSlider.connect('notify::value', () => {
            const v = MIN_CONTRAST + this._contrastSlider.value * (MAX_CONTRAST - MIN_CONTRAST);
            this._settings.set_double('contrast', Math.round(v * 20) / 20);   // 0.05 一格
        });
        this.menu.addMenuItem(new PopupMenu.PopupSeparatorMenuItem());
        const colorItem = new PopupMenu.PopupMenuItem('框選恢復彩色… Ctrl+Alt+R');
        colorItem.connect('activate', () => pickRegion('color'));
        this.menu.addMenuItem(colorItem);
        const invertItem = new PopupMenu.PopupMenuItem('框選反轉… Ctrl+Alt+I');
        invertItem.connect('activate', () => pickRegion('invert'));
        this.menu.addMenuItem(invertItem);
        const clearItem = new PopupMenu.PopupMenuItem('清除所有區塊');
        clearItem.connect('activate', () => clearRegions());
        this.menu.addMenuItem(clearItem);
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
        const contrast = this._settings.get_double('contrast');
        this._contrastLabel.label.text = `對比：${Math.round(contrast * 100)}%` + (Math.abs(contrast - 1) < 0.01 ? '（原本）' : '');
        const cv = (contrast - MIN_CONTRAST) / (MAX_CONTRAST - MIN_CONTRAST);
        if (Math.abs(this._contrastSlider.value - cv) > 0.005) {
            this._contrastSlider.block_signal_handler(this._contrastId);
            this._contrastSlider.value = Math.min(1, Math.max(0, cv));
            this._contrastSlider.unblock_signal_handler(this._contrastId);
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
        this._picker = new RegionPicker((rect, click, kind) => this._onPicked(rect, click, kind));
        this._indicator = new EyeCareIndicator(this._settings, () => this.openPreferences(),
            kind => this._pickRegion(kind), () => this._tint.clearRegions());
        Main.panel.addToStatusArea(this.uuid, this._indicator);
        this._apply();
        this._changedId = this._settings.connect('changed', (_s, key) => {
            if (key === 'mode' || key === 'invert-mode' || key === 'brightness' || key === 'contrast' || key === 'custom-colors')
                this._apply();
        });

        // Ctrl+Alt+E 快速開關
        this._accel = global.display.grab_accelerator(TOGGLE_KEY, Meta.KeyBindingFlags.NONE);
        if (this._accel) {
            Main.wm.allowKeybinding(Meta.external_binding_name_for_action(this._accel),
                Shell.ActionMode.NORMAL | Shell.ActionMode.OVERVIEW | Shell.ActionMode.POPUP);
        }
        // Ctrl+Alt+R 框選恢復彩色、Ctrl+Alt+I 框選反轉
        this._regionAccels = {};
        for (const [kind, key] of [['color', COLOR_KEY], ['invert', INVERT_KEY]]) {
            const id = global.display.grab_accelerator(key, Meta.KeyBindingFlags.NONE);
            if (!id)
                continue;
            Main.wm.allowKeybinding(Meta.external_binding_name_for_action(id),
                Shell.ActionMode.NORMAL | Shell.ActionMode.OVERVIEW);
            this._regionAccels[id] = kind;
        }
        this._accelId = global.display.connect('accelerator-activated', (_d, action) => {
            if (action === this._accel)
                this._toggle();
            else if (this._regionAccels[action])
                this._pickRegion(this._regionAccels[action]);
        });
    }

    _pickRegion(kind) {
        if (this._settings.get_uint('mode') === 0) {
            Main.notify('EyeCare 護眼', '護眼關著的時候不能選區塊，請先按 Ctrl+Alt+E 打開');
            return;
        }
        if (Main.overview.visible)
            Main.overview.hide();
        this._picker.start(kind);
    }

    _onPicked(rect, click, kind) {
        if (!this._tint)
            return;
        if (rect) {
            if (!this._tint.addRegion(rect.x, rect.y, rect.w, rect.h, kind))
                Main.notify('EyeCare 護眼', `方塊要拉在程式視窗上（每個視窗最多 ${MAX_REGIONS} 個區塊）`);
        } else if (click) {
            this._tint.removeRegionAt(click[0], click[1]);
        }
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
        const contrast = Math.min(MAX_CONTRAST, Math.max(MIN_CONTRAST, this._settings.get_double('contrast')));
        this._tint.set(modes[mode][1], this._settings.get_uint('invert-mode'), bright, contrast);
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
        for (const id of Object.keys(this._regionAccels).map(Number)) {
            Main.wm.allowKeybinding(Meta.external_binding_name_for_action(id), Shell.ActionMode.NONE);
            global.display.ungrab_accelerator(id);
        }
        this._regionAccels = {};
        this._picker.destroy();
        this._picker = null;
        this._settings.disconnect(this._changedId);
        this._tint.destroy();
        this._tint = null;
        this._indicator.destroy();
        this._indicator = null;
        this._settings = null;
    }
}

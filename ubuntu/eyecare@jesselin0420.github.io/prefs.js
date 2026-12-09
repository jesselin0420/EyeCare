// EyeCare 護眼：設定頁（自訂顏色）
//
// 內建的「綠色」「琥珀色」固定不動；可以另外新增顏色，用調色盤選字色和底色。
// 自訂顏色存在設定 custom-colors 裡，每個是「名稱|#字色|#底色」。

import Adw from 'gi://Adw';
import Gdk from 'gi://Gdk';
import Gtk from 'gi://Gtk';

import {ExtensionPreferences} from 'resource:///org/gnome/Shell/Extensions/js/extensions/prefs.js';

const BUILTIN = [
    ['綠色', '#33DD66', '#0A100A'],
    ['琥珀色', '#FFB000', '#120C04'],
];
const FIRST_CUSTOM_MODE = 3;     // mode 0＝關閉、1＝綠色、2＝琥珀色，自訂顏色從 3 開始

function toRgba(hex) {
    const c = new Gdk.RGBA();
    c.parse(hex);
    return c;
}

function toHex(rgba) {
    const h = v => Math.round(Math.min(1, Math.max(0, v)) * 255).toString(16).padStart(2, '0');
    return `#${h(rgba.red)}${h(rgba.green)}${h(rgba.blue)}`.toUpperCase();
}

// 選了字色以後，自動配一個很深的同色系底色
function darkVersion(hex) {
    const c = toRgba(hex);
    const k = 0.07;
    const d = new Gdk.RGBA({red: c.red * k, green: c.green * k, blue: c.blue * k, alpha: 1});
    return toHex(d);
}

function parse(entry) {
    const [name, fg, bg] = entry.split('|');
    return {name: name || '自訂', fg: fg || '#66AAFF', bg: bg || '#060A12'};
}

// 預覽：底色上寫一個字色的「字」
function swatch(fg, bg) {
    const label = new Gtk.Label({label: '字', valign: Gtk.Align.CENTER, width_request: 36, height_request: 28});
    const css = new Gtk.CssProvider();
    label._css = css;
    label.get_style_context().add_provider(css, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION);
    label.setColors = (f, b) => css.load_from_string(
        `label { background-color: ${b}; color: ${f}; border-radius: 6px; font-weight: bold; }`);
    label.setColors(fg, bg);
    return label;
}

export default class EyeCarePrefs extends ExtensionPreferences {
    fillPreferencesWindow(window) {
        const settings = this.getSettings();
        window._settings = settings;
        window.set_default_size(560, 640);
        window.set_title('EyeCare 護眼：自訂顏色');

        const page = new Adw.PreferencesPage();
        window.add(page);

        // 內建顏色（不能改）
        const builtin = new Adw.PreferencesGroup({
            title: '內建顏色',
            description: '這兩個固定不動，隨時可以用',
        });
        for (const [name, fg, bg] of BUILTIN) {
            const row = new Adw.ActionRow({title: name, subtitle: `字色 ${fg}　底色 ${bg}`});
            row.add_prefix(swatch(fg, bg));
            builtin.add(row);
        }
        page.add(builtin);

        // 自訂顏色
        const group = new Adw.PreferencesGroup({
            title: '自訂顏色',
            description: '按色塊打開調色盤。底色建議用很深的顏色；選字色時會自動配一個同色系的深底色，之後也可以自己改。',
        });
        const addButton = new Gtk.Button({
            child: new Adw.ButtonContent({icon_name: 'list-add-symbolic', label: '新增顏色'}),
            valign: Gtk.Align.CENTER,
        });
        group.set_header_suffix(addButton);
        page.add(group);

        let rows = [];
        const read = () => settings.get_strv('custom-colors').map(parse);
        const write = list => settings.set_strv('custom-colors', list.map(c => `${c.name.replace(/\|/g, ' ')}|${c.fg}|${c.bg}`));

        const rebuild = () => {
            for (const r of rows)
                group.remove(r);
            rows = [];
            const list = read();
            if (list.length === 0) {
                const empty = new Adw.ActionRow({title: '還沒有自訂顏色，按右上角「新增顏色」'});
                group.add(empty);
                rows.push(empty);
            }
            list.forEach((c, i) => {
                const row = new Adw.EntryRow({title: '名稱', text: c.name, show_apply_button: true});
                const preview = swatch(c.fg, c.bg);
                row.add_prefix(preview);

                const dialog = new Gtk.ColorDialog({with_alpha: false});
                const fgBtn = new Gtk.ColorDialogButton({dialog, rgba: toRgba(c.fg), valign: Gtk.Align.CENTER,
                    tooltip_text: '字色'});
                const bgBtn = new Gtk.ColorDialogButton({dialog, rgba: toRgba(c.bg), valign: Gtk.Align.CENTER,
                    tooltip_text: '底色'});
                const box = new Gtk.Box({spacing: 6, valign: Gtk.Align.CENTER});
                box.append(new Gtk.Label({label: '字色'}));
                box.append(fgBtn);
                box.append(new Gtk.Label({label: '底色'}));
                box.append(bgBtn);
                row.add_suffix(box);

                const del = new Gtk.Button({icon_name: 'user-trash-symbolic', valign: Gtk.Align.CENTER,
                    tooltip_text: '刪除這個顏色'});
                del.add_css_class('flat');
                row.add_suffix(del);

                const update = change => {
                    const cur = read();
                    if (!cur[i])
                        return;
                    Object.assign(cur[i], change);
                    preview.setColors(cur[i].fg, cur[i].bg);
                    write(cur);
                };
                fgBtn.connect('notify::rgba', () => {
                    const fg = toHex(fgBtn.rgba);
                    const cur = read()[i];
                    // 底色還是上一個字色自動配的 → 跟著換
                    if (cur && cur.bg === darkVersion(cur.fg)) {
                        const bg = darkVersion(fg);
                        bgBtn.rgba = toRgba(bg);
                        update({fg, bg});
                    } else {
                        update({fg});
                    }
                });
                bgBtn.connect('notify::rgba', () => update({bg: toHex(bgBtn.rgba)}));
                row.connect('apply', () => update({name: row.text.trim() || '自訂'}));
                del.connect('clicked', () => {
                    const cur = read();
                    cur.splice(i, 1);
                    // 正在用的顏色往前移，或被刪掉了就改回綠色
                    const mode = settings.get_uint('mode');
                    const removed = FIRST_CUSTOM_MODE + i;
                    if (mode === removed)
                        settings.set_uint('mode', 1);
                    else if (mode > removed)
                        settings.set_uint('mode', mode - 1);
                    const last = settings.get_uint('last-mode');
                    if (last === removed)
                        settings.set_uint('last-mode', 1);
                    else if (last > removed)
                        settings.set_uint('last-mode', last - 1);
                    write(cur);
                    rebuild();
                });

                group.add(row);
                rows.push(row);
            });
        };

        addButton.connect('clicked', () => {
            const list = read();
            const fg = '#66AAFF';
            list.push({name: `自訂 ${list.length + 1}`, fg, bg: darkVersion(fg)});
            write(list);
            rebuild();
            // 新的顏色馬上用上，方便看效果
            settings.set_uint('mode', FIRST_CUSTOM_MODE + list.length - 1);
        });

        rebuild();
    }
}

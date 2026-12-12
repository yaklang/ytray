import Gio from 'gi://Gio';
import GLib from 'gi://GLib';
import St from 'gi://St';
import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';
import * as Main from 'resource:///org/gnome/shell/ui/main.js';

const UUID = 'ytray-feedback@yaklang.io';
const CURSOR_SIZE = 180;
const CURSOR_HOTSPOT = 90;

function color(hex, alpha = 1) {
    const value = hex.replace('#', '');
    return [
        parseInt(value.slice(0, 2), 16) / 255,
        parseInt(value.slice(2, 4), 16) / 255,
        parseInt(value.slice(4, 6), 16) / 255,
        alpha,
    ];
}

export default class YtrayFeedbackExtension extends Extension {
    enable() {
        this._border = [];
        this._cursor = null;
        this._state = null;
        this._monitor = null;
        const path = this._feedbackPath();
        GLib.mkdir_with_parents(GLib.path_get_dirname(path), 0o700);
        this._file = Gio.File.new_for_path(path);
        this._monitorsChanged = Main.layoutManager.connect(
            'monitors-changed', () => this._rebuildBorders());
        try {
            const directory = this._file.get_parent();
            this._monitor = directory.monitor_directory(Gio.FileMonitorFlags.NONE, null);
            this._monitor.connect('changed', () => this._load());
        } catch (_error) {
            this._monitor = null;
        }
        this._load();
    }

    disable() {
        if (this._monitor) {
            this._monitor.cancel();
            this._monitor = null;
        }
        if (this._monitorsChanged) {
            Main.layoutManager.disconnect(this._monitorsChanged);
            this._monitorsChanged = 0;
        }
        this._clearBorders();
        this._removeCursor();
        this._state = null;
    }

    _feedbackPath() {
        const runtime = GLib.getenv('XDG_RUNTIME_DIR');
        const root = runtime || GLib.build_filenamev([GLib.get_home_dir(), '.cache']);
        return GLib.build_filenamev([root, 'ytray', 'feedback.json']);
    }

    _load() {
        try {
            const [, contents] = this._file.load_contents(null);
            const text = new TextDecoder().decode(contents);
            this._apply(JSON.parse(text));
        } catch (_error) {
            this._apply({visible: false});
        }
    }

    _apply(state) {
        this._state = state || {visible: false};
        const visible = this._state.visible === true;
        if (!visible) {
            for (const border of this._border)
                border.hide();
            if (this._cursor)
                this._cursor.hide();
            return;
        }
        const phase = this._state.phase || 'running';
        this._phase = phase;
        const borderColor = phase === 'failed' ? '#ff9e90'
            : phase === 'completed' ? '#98dcb8' : '#f7ba8e';
        this._borderColor = borderColor;
        if (this._border.length === 0)
            this._rebuildBorders();
        else {
            for (const border of this._border) {
                border.set_style(`border: 3px solid ${borderColor}; border-radius: 12px;`);
                border.show();
            }
        }
        this._updateCursor(this._state.cursor);
    }

    _rebuildBorders() {
        this._clearBorders();
        if (!this._state || this._state.visible !== true)
            return;
        const borderColor = this._borderColor || '#f7ba8e';
        for (const monitor of Main.layoutManager.monitors) {
            const border = new St.Widget({
                style: `border: 3px solid ${borderColor}; border-radius: 12px;`,
                reactive: false,
                can_focus: false,
            });
            border.set_position(monitor.x, monitor.y);
            border.set_size(monitor.width, monitor.height);
            Main.layoutManager.addChrome(border, {
                affectsInputRegion: false,
                affectsStruts: false,
                trackFullscreen: true,
            });
            this._border.push(border);
        }
    }

    _clearBorders() {
        for (const border of this._border) {
            Main.layoutManager.removeChrome(border);
            border.destroy();
        }
        this._border = [];
    }

    _updateCursor(cursor) {
        if (!cursor || !Number.isFinite(cursor.x) || !Number.isFinite(cursor.y)) {
            if (this._cursor)
                this._cursor.hide();
            return;
        }
        if (!this._cursor)
            this._createCursor();
        this._cursor.set_position(
            Math.round(cursor.x) - CURSOR_HOTSPOT,
            Math.round(cursor.y) - CURSOR_HOTSPOT);
        this._cursorAction = cursor.action || '';
        this._cursor.queue_repaint();
        this._cursor.show();
    }

    _createCursor() {
        const area = new St.DrawingArea({
            reactive: false,
            can_focus: false,
        });
        area.set_size(CURSOR_SIZE, CURSOR_SIZE);
        area.connect('repaint', () => this._drawCursor(area));
        Main.layoutManager.addChrome(area, {
            affectsInputRegion: false,
            affectsStruts: false,
            trackFullscreen: true,
        });
        this._cursor = area;
    }

    _drawCursor(area) {
        const cr = area.get_context();
        const center = CURSOR_HOTSPOT;
        const ring = color('#c96b50', 0.95);
        const glow = color('#c96b50', 0.18);
        cr.setSourceRGBA(...glow);
        cr.arc(center, center, 46, 0, Math.PI * 2);
        cr.fill();
        cr.setSourceRGBA(...ring);
        cr.setLineWidth(3);
        cr.arc(center, center, 38, 0, Math.PI * 2);
        cr.stroke();
        cr.setSourceRGBA(...color('#c96b50', 1));
        cr.moveTo(center - 2, center - 16);
        cr.lineTo(center + 24, center);
        cr.lineTo(center + 5, center + 5);
        cr.lineTo(center, center + 20);
        cr.closePath();
        cr.fill();
        cr.$dispose();
    }

    _removeCursor() {
        if (this._cursor) {
            Main.layoutManager.removeChrome(this._cursor);
            this._cursor.destroy();
            this._cursor = null;
        }
    }
}

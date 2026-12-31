//! Bundled GNOME Shell overlay and its file-based control channel.
//!
//! GNOME Wayland has no layer-shell. The only way to draw above all windows
//! without a third-party package is a Shell extension. YTray ships the
//! extension in its binary, installs it per user, and publishes feedback to a
//! runtime JSON file. The extension is loaded on the next Shell start.

use std::fs;
use std::path::PathBuf;
use std::process::Command;

use crate::desktop::feedback::DesktopFeedback;

pub const UUID: &str = "ytray-feedback@yaklang.io";
const EXTENSION_JS: &str = include_str!("../../gnome-extension/extension.js");
const METADATA_JSON: &str = include_str!("../../gnome-extension/metadata.json");

#[derive(Debug, Clone, Copy, Default)]
pub struct InstallOutcome {
    pub installed: bool,
    pub enabled: bool,
}

#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct OverlayStatus {
    /// The bundled extension files are present and current.
    pub installed: bool,
    /// The UUID is in the user's enabled-extensions list.
    pub enabled: bool,
    /// The running GNOME Shell has loaded and enabled the extension.
    pub active: bool,
}

impl OverlayStatus {
    pub fn needs_login(self) -> bool {
        self.installed && self.enabled && !self.active
    }
}

pub fn is_gnome_wayland() -> bool {
    let desktop = std::env::var("XDG_CURRENT_DESKTOP").unwrap_or_default();
    let session = std::env::var("XDG_SESSION_TYPE").unwrap_or_default();
    desktop.to_ascii_lowercase().contains("gnome")
        && session.eq_ignore_ascii_case("wayland")
        && std::env::var_os("WAYLAND_DISPLAY").is_some()
}

fn extension_root() -> Option<PathBuf> {
    let data = std::env::var_os("XDG_DATA_HOME")
        .map(PathBuf::from)
        .or_else(|| {
            std::env::var_os("HOME").map(|home| PathBuf::from(home).join(".local/share"))
        })?;
    Some(data.join("gnome-shell/extensions").join(UUID))
}

fn runtime_file() -> Option<PathBuf> {
    let runtime = std::env::var_os("XDG_RUNTIME_DIR")
        .map(PathBuf::from)
        .or_else(|| std::env::var_os("HOME").map(|home| PathBuf::from(home).join(".cache")))?;
    Some(runtime.join("ytray/feedback.json"))
}

pub fn status() -> OverlayStatus {
    let installed = files_current();
    let enabled = enabled_in_settings();
    let active = enabled && installed && active_in_shell();
    OverlayStatus {
        installed,
        enabled,
        active,
    }
}

fn files_current() -> bool {
    let Some(root) = extension_root() else {
        return false;
    };
    fs::read_to_string(root.join("metadata.json"))
        .ok()
        .as_deref()
        == Some(METADATA_JSON)
        && fs::read_to_string(root.join("extension.js"))
            .ok()
            .as_deref()
            == Some(EXTENSION_JS)
}

fn enabled_in_settings() -> bool {
    Command::new("gsettings")
        .args(["get", "org.gnome.shell", "enabled-extensions"])
        .output()
        .map(|output| String::from_utf8_lossy(&output.stdout).contains(UUID))
        .unwrap_or(false)
}

fn active_in_shell() -> bool {
    Command::new("gdbus")
        .args([
            "call",
            "--session",
            "--dest",
            "org.gnome.Shell.Extensions",
            "--object-path",
            "/org/gnome/Shell/Extensions",
            "--method",
            "org.gnome.Shell.Extensions.GetExtensionInfo",
            UUID,
        ])
        .output()
        .map(|output| {
            let text = String::from_utf8_lossy(&output.stdout);
            output.status.success()
                && (text.contains("'state': <1>")
                    || text.contains("'state': 1")
                    || text.contains("'state': uint32 1"))
        })
        .unwrap_or(false)
}

pub fn install() -> InstallOutcome {
    let Some(root) = extension_root() else {
        return InstallOutcome::default();
    };
    let mut outcome = InstallOutcome::default();
    let metadata = root.join("metadata.json");
    let script = root.join("extension.js");
    if !files_current() {
        if fs::create_dir_all(&root).is_err()
            || fs::write(&metadata, METADATA_JSON).is_err()
            || fs::write(&script, EXTENSION_JS).is_err()
        {
            crate::logging::warn("GNOME 整屏覆盖：扩展写入失败");
            return outcome;
        }
        outcome.installed = true;
    }
    // Enable is idempotent. A newly copied extension is only scanned by the
    // next Shell start, so `gnome-extensions enable` may report "not found" in
    // the current session. In that case add the UUID to the enabled list so it
    // starts after the required logout.
    outcome.enabled = Command::new("gnome-extensions")
        .args(["enable", UUID])
        .status()
        .map(|status| status.success())
        .unwrap_or(false);
    if !outcome.enabled {
        outcome.enabled = append_enabled_extension();
    }
    if outcome.installed {
        crate::logging::info("GNOME 整屏覆盖：扩展已安装，注销后生效");
    }
    outcome
}

fn append_enabled_extension() -> bool {
    let Ok(output) = Command::new("gsettings")
        .args(["get", "org.gnome.shell", "enabled-extensions"])
        .output()
    else {
        return false;
    };
    let current = String::from_utf8_lossy(&output.stdout);
    if current.contains(UUID) {
        return true;
    }
    let mut ids: Vec<String> = current
        .split('\'')
        .skip(1)
        .step_by(2)
        .map(str::to_string)
        .collect();
    ids.push(UUID.to_string());
    let value = format!(
        "[{}]",
        ids.iter()
            .map(|id| format!("'{id}'"))
            .collect::<Vec<_>>()
            .join(", ")
    );
    Command::new("gsettings")
        .args(["set", "org.gnome.shell", "enabled-extensions", &value])
        .status()
        .map(|status| status.success())
        .unwrap_or(false)
}

pub fn publish(feedback: Option<&DesktopFeedback>) {
    let Some(path) = runtime_file() else {
        return;
    };
    let Some(parent) = path.parent() else {
        return;
    };
    if fs::create_dir_all(parent).is_err() {
        return;
    }
    let visible = feedback.is_some_and(DesktopFeedback::visible);
    let (phase, cursor) = match feedback.filter(|feedback| feedback.visible()) {
        Some(feedback) => (
            match feedback.phase {
                crate::desktop::feedback::FeedbackPhase::Running => "running",
                crate::desktop::feedback::FeedbackPhase::Completed => "completed",
                crate::desktop::feedback::FeedbackPhase::Failed => "failed",
            },
            feedback.cursor.as_ref().map(|cursor| {
                serde_json::json!({
                    "x": cursor.x,
                    "y": cursor.y,
                    "action": cursor.action,
                })
            }),
        ),
        None => ("running", None),
    };
    let payload = serde_json::json!({
        "visible": visible,
        "phase": phase,
        "cursor": cursor,
    });
    let temporary = path.with_extension("json.tmp");
    if fs::write(&temporary, payload.to_string()).is_ok() {
        let _ = fs::rename(&temporary, &path);
    }
}

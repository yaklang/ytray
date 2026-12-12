//! X11 screen-edge border for desktop-control feedback.
//!
//! A Wayland client cannot place a global overlay without a compositor
//! protocol (GNOME has no layer-shell). X11 can: four override-redirect strips
//! around the root window are enough, and an empty input shape keeps clicks
//! going to the window underneath.

use std::sync::mpsc::{self, Sender};
use std::thread::{self, JoinHandle};

use x11rb::connection::Connection;
use x11rb::protocol::shape::{ConnectionExt as _, SK, SO};
use x11rb::protocol::xproto::*;
use x11rb::rust_connection::RustConnection;
use x11rb::wrapper::ConnectionExt as _;

enum Command {
    Show(u32),
    Hide,
    Quit,
}

pub struct DesktopBorder {
    tx: Sender<Command>,
    thread: Option<JoinHandle<()>>,
}

impl DesktopBorder {
    pub fn new() -> Self {
        let (tx, rx) = mpsc::channel();
        let thread = thread::Builder::new()
            .name("ytray-x11-border".into())
            .spawn(move || run(rx))
            .ok();
        Self { tx, thread }
    }

    pub fn show(&self, color: u32) {
        let _ = self.tx.send(Command::Show(color));
    }

    pub fn hide(&self) {
        let _ = self.tx.send(Command::Hide);
    }
}

impl Default for DesktopBorder {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for DesktopBorder {
    fn drop(&mut self) {
        let _ = self.tx.send(Command::Quit);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

fn run(rx: mpsc::Receiver<Command>) {
    let mut conn = None;
    let mut windows: Vec<Window> = Vec::new();
    let mut color = 0;
    while let Ok(command) = rx.recv() {
        match command {
            Command::Show(next) => {
                if conn.is_none() {
                    conn = RustConnection::connect(None)
                        .ok()
                        .map(|(connection, _)| connection);
                }
                let Some(connection) = conn.as_ref() else {
                    continue;
                };
                if windows.is_empty() || next != color {
                    destroy(connection, &mut windows);
                    windows = create(connection, next).unwrap_or_default();
                    color = next;
                } else {
                    for window in &windows {
                        let _ = connection.configure_window(
                            *window,
                            &ConfigureWindowAux::new().stack_mode(StackMode::ABOVE),
                        );
                    }
                    let _ = connection.flush();
                }
            }
            Command::Hide => {
                if let Some(connection) = conn.as_ref() {
                    destroy(connection, &mut windows);
                    let _ = connection.flush();
                }
            }
            Command::Quit => {
                if let Some(connection) = conn.as_ref() {
                    destroy(connection, &mut windows);
                    let _ = connection.flush();
                }
                return;
            }
        }
    }
}

fn destroy(conn: &RustConnection, windows: &mut Vec<Window>) {
    for window in windows.drain(..) {
        let _ = conn.unmap_window(window);
        let _ = conn.destroy_window(window);
    }
}

fn create(conn: &RustConnection, color: u32) -> Option<Vec<Window>> {
    let screen = conn.setup().roots.first()?;
    let root = screen.root;
    let geometry = conn.get_geometry(root).ok()?.reply().ok()?;
    let (width, height) = (geometry.width, geometry.height);
    // 2x desktops still get a clearly visible 8 logical pixels.
    let thickness = 16u16;
    let mut windows = Vec::with_capacity(4);
    let positions = [
        (0i16, 0i16, width, thickness),
        (
            0,
            i16::try_from(height.saturating_sub(thickness)).ok()?,
            width,
            thickness,
        ),
        (0, 0, thickness, height),
        (
            i16::try_from(width.saturating_sub(thickness)).ok()?,
            0,
            thickness,
            height,
        ),
    ];
    let above = conn
        .intern_atom(false, b"_NET_WM_STATE_ABOVE")
        .ok()?
        .reply()
        .ok()?
        .atom;
    let state = conn
        .intern_atom(false, b"_NET_WM_STATE")
        .ok()?
        .reply()
        .ok()?
        .atom;
    for (x, y, w, h) in positions {
        let window = conn.generate_id().ok()?;
        conn.create_window(
            screen.root_depth,
            window,
            root,
            x,
            y,
            w,
            h,
            0,
            WindowClass::INPUT_OUTPUT,
            screen.root_visual,
            &CreateWindowAux::new()
                .background_pixel(color)
                .override_redirect(1)
                .event_mask(EventMask::NO_EVENT),
        )
        .ok()?;
        // Clicks and wheel events must reach the desktop under the border.
        let _ = conn.shape_rectangles(
            SO::SET,
            SK::INPUT,
            ClipOrdering::UNSORTED,
            window,
            0,
            0,
            &[],
        );
        let gc = conn.generate_id().ok()?;
        conn.create_gc(gc, window, &CreateGCAux::new().foreground(color))
            .ok()?;
        conn.poly_fill_rectangle(
            window,
            gc,
            &[Rectangle {
                x: 0,
                y: 0,
                width: w,
                height: h,
            }],
        )
        .ok()?;
        let _ = conn.change_property32(PropMode::REPLACE, window, state, AtomEnum::ATOM, &[above]);
        conn.map_window(window).ok()?;
        conn.configure_window(
            window,
            &ConfigureWindowAux::new().stack_mode(StackMode::ABOVE),
        )
        .ok()?;
        windows.push(window);
    }
    let _ = conn.flush();
    Some(windows)
}

/// Make an X11 window transparent to pointer events. Used by the floating
/// feedback card so it never covers the target the operator is controlling.
pub fn set_x11_click_through(window: u32) {
    let Ok((conn, _)) = RustConnection::connect(None) else {
        return;
    };
    let _ = conn.shape_rectangles(
        SO::SET,
        SK::INPUT,
        ClipOrdering::UNSORTED,
        window,
        0,
        0,
        &[],
    );
    let _ = conn.flush();
}

/// Set an X11 window's input shape to empty by matching its title.
///
/// GPUI 0.2's X11 backend does not implement `HasWindowHandle`, so the native
/// window id has to be found from the X server after creation.
pub fn set_x11_click_through_by_title(title: &str) {
    if crate::desktop::detect_session() != crate::desktop::SessionKind::X11 {
        return;
    }
    let Ok((conn, _)) = RustConnection::connect(None) else {
        return;
    };
    for _ in 0..40 {
        let Ok(tree) = conn.query_tree(conn.setup().roots[0].root) else {
            return;
        };
        let Ok(tree) = tree.reply() else {
            return;
        };
        for window in tree.children {
            let wm_name = conn
                .get_property(false, window, AtomEnum::WM_NAME, AtomEnum::STRING, 0, 1024)
                .ok()
                .and_then(|cookie| cookie.reply().ok())
                .filter(|reply| reply.value == title.as_bytes())
                .is_some();
            if wm_name {
                let _ = conn.shape_rectangles(
                    SO::SET,
                    SK::INPUT,
                    ClipOrdering::UNSORTED,
                    window,
                    0,
                    0,
                    &[],
                );
                let _ = conn.flush();
                return;
            }
        }
        std::thread::sleep(std::time::Duration::from_millis(25));
    }
}

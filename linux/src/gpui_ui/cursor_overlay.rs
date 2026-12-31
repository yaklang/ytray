//! Click-through ring that follows the real pointer during desktop control.
//!
//! It is a cue, not a second input device. The real pointer remains
//! authoritative; the ring makes the injected click position visible.

use gpui::{div, prelude::*, px, rgb, rgba, Context, IntoElement, Render};

pub(crate) struct CursorOverlay;

impl Render for CursorOverlay {
    fn render(&mut self, _window: &mut gpui::Window, _cx: &mut Context<Self>) -> impl IntoElement {
        let terracotta = rgb(crate::desktop::feedback::TERRACOTTA);
        div()
            .size_full()
            .flex()
            .items_center()
            .justify_center()
            .child(
                div()
                    .w(px(86.))
                    .h(px(86.))
                    .rounded_full()
                    .border_2()
                    .border_color(terracotta)
                    .bg(rgba(0xc96b5024))
                    .flex()
                    .items_center()
                    .justify_center()
                    .child(
                        div()
                            .text_size(px(30.))
                            .font_weight(gpui::FontWeight::BOLD)
                            .text_color(terracotta)
                            .child("➤"),
                    ),
            )
    }
}

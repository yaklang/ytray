//! Floating desktop-control card.
//!
//! Kept in a separate always-on-top window so the steps stay visible while the
//! operator looks at the target application, not at the YTray console.

use std::sync::{Arc, Mutex};

use gpui::{div, prelude::*, px, rgb, rgba, Context, IntoElement, Render};

use crate::desktop::feedback::{FeedbackPhase, StepState};
use crate::engine::Engine;

pub(crate) struct FeedbackPopup {
    engine: Arc<Mutex<Engine>>,
}

impl FeedbackPopup {
    pub(crate) fn new(engine: Arc<Mutex<Engine>>) -> Self {
        Self { engine }
    }

    fn feedback(&self) -> Option<crate::desktop::feedback::DesktopFeedback> {
        self.engine
            .lock()
            .ok()
            .and_then(|engine| engine.desktop_feedback.clone())
            .filter(|feedback| feedback.visible())
    }

    fn card(&self, feedback: &crate::desktop::feedback::DesktopFeedback) -> impl IntoElement {
        let color = rgb(feedback.phase_color());
        let soft = match feedback.phase {
            FeedbackPhase::Running => rgba(0xf7ba8e28),
            FeedbackPhase::Completed => rgba(0x98dcb828),
            FeedbackPhase::Failed => rgba(0xff9e9028),
        };
        let description = feedback
            .error
            .clone()
            .unwrap_or_else(|| feedback.description.clone());
        let feedback_color = if feedback.phase == FeedbackPhase::Failed {
            rgb(0xb9412f)
        } else {
            rgb(0x6b7280)
        };
        let mut steps = div().flex().items_center().gap_1p5();
        for (index, step) in feedback.steps.iter().enumerate() {
            if index > 0 {
                steps = steps.child(
                    div()
                        .text_size(px(12.))
                        .text_color(rgb(0x9ca3af))
                        .child("›"),
                );
            }
            let (foreground, background) = match step.state {
                StepState::Done => (rgb(0x15803d), rgb(0xdcfce7)),
                StepState::Active => (color, soft),
                StepState::Failed => (rgb(0xb91c1c), rgb(0xffe4e6)),
                StepState::Pending => (rgb(0x6b7280), rgb(0xf3f4f6)),
            };
            let marker = if step.state == StepState::Done {
                "✓".to_string()
            } else {
                (index + 1).to_string()
            };
            steps = steps.child(
                div()
                    .flex()
                    .items_center()
                    .gap_1p5()
                    .h(px(26.))
                    .px_2()
                    .rounded(px(7.))
                    .bg(background)
                    .border_1()
                    .border_color(if step.state == StepState::Active {
                        color
                    } else {
                        background
                    })
                    .child(
                        div()
                            .w(px(16.))
                            .h(px(16.))
                            .rounded_full()
                            .flex()
                            .items_center()
                            .justify_center()
                            .bg(foreground)
                            .text_size(px(9.))
                            .font_weight(gpui::FontWeight::BOLD)
                            .text_color(rgb(0xffffff))
                            .child(marker),
                    )
                    .child(
                        div()
                            .text_size(px(11.))
                            .font_weight(gpui::FontWeight::MEDIUM)
                            .text_color(foreground)
                            .child(step.label.clone()),
                    ),
            );
        }
        div()
            .w(px(660.))
            .rounded(px(14.))
            .bg(rgb(0xffffff))
            .border_2()
            .border_color(color)
            .px_4()
            .py_3()
            .shadow_lg()
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .gap_3()
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap_2()
                            .min_w(px(0.))
                            .child(
                                div()
                                    .w(px(28.))
                                    .h(px(28.))
                                    .rounded(px(8.))
                                    .flex()
                                    .items_center()
                                    .justify_center()
                                    .bg(rgb(crate::desktop::feedback::TERRACOTTA))
                                    .text_size(px(11.))
                                    .font_weight(gpui::FontWeight::BOLD)
                                    .text_color(rgb(0xffffff))
                                    .child("AI"),
                            )
                            .child(
                                div()
                                    .flex()
                                    .flex_col()
                                    .min_w(px(0.))
                                    .child(
                                        div()
                                            .text_size(px(13.5))
                                            .font_weight(gpui::FontWeight::SEMIBOLD)
                                            .text_color(rgb(0x111827))
                                            .child(format!("电脑控制 · {}", feedback.title)),
                                    )
                                    .child(
                                        div()
                                            .text_size(px(11.))
                                            .text_color(feedback_color)
                                            .truncate()
                                            .child(description),
                                    ),
                            ),
                    )
                    .child(
                        div()
                            .flex_shrink_0()
                            .px_2()
                            .py_1()
                            .rounded_full()
                            .bg(soft)
                            .text_size(px(10.5))
                            .font_weight(gpui::FontWeight::SEMIBOLD)
                            .text_color(color)
                            .child(feedback.phase_label()),
                    ),
            )
            .child(
                div()
                    .mt_2()
                    .flex()
                    .items_center()
                    .justify_between()
                    .gap_2()
                    .child(steps)
                    .child(
                        div()
                            .text_size(px(10.))
                            .text_color(rgb(0x9ca3af))
                            .child(feedback.context.clone()),
                    ),
            )
    }
}

impl Render for FeedbackPopup {
    fn render(&mut self, _window: &mut gpui::Window, _cx: &mut Context<Self>) -> impl IntoElement {
        div()
            .size_full()
            .flex()
            .items_center()
            .justify_center()
            .when_some(self.feedback(), |this, feedback| {
                this.child(self.card(&feedback))
            })
    }
}

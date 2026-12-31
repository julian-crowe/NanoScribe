#!/usr/bin/env python3
"""
Generates NanoScribe's dark-mode 30-second offline post-processing benchmark chart PNG.
Requires Pillow: pip install pillow
"""

import argparse
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

W, H = 1040, 760
BG = (13, 17, 23)        # #0D1117 GitHub Dark
CARD = (22, 31, 43)      # #161F2B
BORDER = (38, 54, 74)    # #26364A
TEXT = (239, 246, 250)   # #EFF6FA
MUTED = (159, 180, 196)  # #9FB4C4
CYAN = (30, 227, 255)    # #1EE3FF
TEAL = (0, 151, 184)     # #0097B8
SLATE = (74, 92, 110)    # #4A5C6E
AMBER = (246, 173, 85)   # #F6AD55
GRID = (35, 48, 66)


def load_font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont:
    candidates = (
        ["segoeuib.ttf", "DejaVuSans-Bold.ttf", "LiberationSans-Bold.ttf"]
        if bold
        else ["segoeui.ttf", "DejaVuSans.ttf", "LiberationSans-Regular.ttf"]
    )
    for name in candidates:
        try:
            return ImageFont.truetype(name, size)
        except OSError:
            continue
    return ImageFont.load_default()


def render_chart(rules_sec: float, plus_hot_sec: float, plus_cold_sec: float, out_path: Path) -> None:
    img = Image.new("RGB", (W, H), BG)
    draw = ImageDraw.Draw(img)

    f_title = load_font(32, True)
    f_sub = load_font(16, False)
    f_card_title = load_font(22, True)
    f_card_sub = load_font(15, False)
    f_label = load_font(16, True)
    f_label_sub = load_font(13, False)
    f_val = load_font(20, True)
    f_note = load_font(13, False)
    f_axis = load_font(14, False)
    f_leg_bold = load_font(17, True)
    f_leg_reg = load_font(16, False)

    draw.text((44, 28), "NanoScribe — Offline Post-Processing Benchmark", fill=TEXT, font=f_title)
    draw.text(
        (44, 72),
        "Added post-submit processing time after live TinyASR speech recognition  •  Windows 11 x64  •  100% Offline",
        fill=MUTED,
        font=f_sub,
    )

    x0, y0, pw, ph = 44, 114, W - 88, 466
    draw.rounded_rectangle([x0, y0, x0 + pw, y0 + ph], radius=16, fill=CARD, outline=BORDER, width=2)
    draw.text((x0 + 28, y0 + 20), "30-Second Message", fill=TEXT, font=f_card_title)
    draw.text((x0 + 28, y0 + 50), "42 words  •  Everyday SMS / WhatsApp / Email", fill=MUTED, font=f_card_sub)

    chart_x0 = x0 + 215
    chart_x1 = x0 + pw - 40
    chart_w = chart_x1 - chart_x0
    chart_y0 = y0 + 96
    chart_y1 = y0 + ph - 58
    max_sec = max(2.05, plus_cold_sec * 1.6)
    ticks = [0, 0.5, 1.0, 1.5, 2.0]

    for t in ticks:
        if t > max_sec:
            continue
        gx = int(chart_x0 + (t / max_sec) * chart_w)
        draw.line([(gx, chart_y0), (gx, chart_y1)], fill=GRID, width=1)
        t_lbl = f"{t:g}s"
        bbox = draw.textbbox((0, 0), t_lbl, font=f_axis)
        draw.text((gx - (bbox[2] - bbox[0]) // 2, chart_y1 + 10), t_lbl, fill=MUTED, font=f_axis)

    draw.line([(chart_x0, chart_y0), (chart_x0, chart_y1)], fill=BORDER, width=2)

    pct_faster = int(round((1.0 - (plus_hot_sec / max(plus_cold_sec, 0.01))) * 100))
    rows = [
        ("Baseline", "(TinyASR)", 0.00, SLATE, TEXT, "Raw transcript (instant)"),
        ("Enhanced AI", "(Built-in • 0 MB)", rules_sec, TEAL, TEXT, "Fillers, stutters & 1/2/3 lists"),
        ("Enhanced AI Plus", "(Hot • <5 min)", plus_hot_sec, CYAN, CYAN, f"{pct_faster}% faster while active in RAM"),
        ("Enhanced AI Plus", "(Cold Start)", plus_cold_sec, AMBER, AMBER, "First run after 5 min idle"),
    ]

    row_h = (chart_y1 - chart_y0) / len(rows)
    bar_h = 44

    for i, (lbl1, lbl2, val, color, val_col, note) in enumerate(rows):
        cy = int(chart_y0 + row_h * i + row_h / 2)
        by0 = cy - bar_h // 2
        by1 = cy + bar_h // 2

        b1 = draw.textbbox((0, 0), lbl1, font=f_label)
        b2 = draw.textbbox((0, 0), lbl2, font=f_label_sub)
        draw.text((chart_x0 - 16 - (b1[2] - b1[0]), cy - 20), lbl1, fill=TEXT, font=f_label)
        draw.text((chart_x0 - 16 - (b2[2] - b2[0]), cy + 3), lbl2, fill=MUTED, font=f_label_sub)

        bw = 7 if val == 0 else max(14, int((val / max_sec) * chart_w))
        bx1 = chart_x0 + bw
        draw.rounded_rectangle([chart_x0, by0, bx1, by1], radius=6, fill=color)

        val_str = "0.00 s" if val == 0 else f"+{val:.2f} s"
        draw.text((bx1 + 16, cy - 21), val_str, fill=val_col, font=f_val)
        draw.text((bx1 + 16, cy + 5), note, fill=MUTED, font=f_note)

    xl = "Added Processing Time (seconds)"
    xb = draw.textbbox((0, 0), xl, font=f_axis)
    draw.text((chart_x0 + (chart_w - (xb[2] - xb[0])) // 2, y0 + ph - 26), xl, fill=MUTED, font=f_axis)

    ly0, ly1 = 598, 732
    draw.rounded_rectangle([44, ly0, W - 44, ly1], radius=14, fill=CARD, outline=BORDER, width=2)

    legend_rows = [
        (SLATE, "Baseline (TinyASR): ", "Fastest raw on-device speech-to-text with zero post-processing."),
        (TEAL,  "Enhanced AI (Built-in • 0 MB): ", "Instant filler removal (um/uh), stutter cleanup & 1/2/3 spoken lists."),
        (CYAN,  "Enhanced AI Plus (~460 MB .gguf): ", "Mid-sentence self-corrections, smart punctuation/quotes & contextual fixes."),
    ]

    for idx, (dot_col, bold_part, desc_part) in enumerate(legend_rows):
        ry = ly0 + 20 + idx * 36
        draw.ellipse([70, ry + 6, 82, ry + 18], fill=dot_col)
        tx = 96
        draw.text((tx, ry), bold_part, fill=TEXT, font=f_leg_bold)
        bb = draw.textbbox((0, 0), bold_part, font=f_leg_bold)
        draw.text((tx + (bb[2] - bb[0]), ry + 1), desc_part, fill=MUTED, font=f_leg_reg)

    out_path.parent.mkdir(parents=True, exist_ok=True)
    img.save(out_path, "PNG")
    print(f"Saved chart to {out_path}")


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate NanoScribe benchmark chart PNG.")
    parser.add_argument("--rules", type=float, default=0.05)
    parser.add_argument("--plus-hot", type=float, default=0.77)
    parser.add_argument("--plus-cold", type=float, default=1.24)
    parser.add_argument("--out", type=Path, default=Path("docs/assets/benchmark.png"))
    args = parser.parse_args()
    render_chart(args.rules, args.plus_hot, args.plus_cold, args.out)


if __name__ == "__main__":
    main()

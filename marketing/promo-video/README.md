# AI Voice Agent promo (45 s, 9:16)

A vertical ad for Reels and TikTok, drawn and animated in code (`index.html`) and recorded to MP4.
The picture and the sound effects are in the video. Add the voiceover and the music in CapCut.

| File (in `out/`) | What it is |
| --- | --- |
| `ai-voice-agent-promo.mp4` | 1080×1920, 30 fps, about 45.5 s, with subtitles burnt in |
| `ai-voice-agent-promo-no-subtitles.mp4` | The same video without subtitles, for CapCut's auto captions |

The animation starts about 0.35 s into each file; the times below are file times.

## Finish it in CapCut

1. **New project**: import one of the MP4s. CapCut picks up the 9:16 ratio from the file.
2. **Voiceover**: for each line below, go to *Text → Add text*, paste the line, then
   *Text to speech*, and pick a natural English voice (use the same voice for every line). Delete
   the text layer and keep the audio clip. Start each clip at the time shown, or when its subtitle
   appears on screen. If a clip runs past the next one, set its speed to 1.1×.
   In the 18.7 s line, type "twenty-four seven" instead of "24/7" so the voice reads it correctly.

   | Starts at | Must end by | Line |
   | --- | --- | --- |
   | 0:00.6 | 0:03.6 | Still handling every customer call manually? |
   | 0:03.9 | 0:09.6 | Missing calls, wasting time and struggling to keep up with customers? |
   | 0:10.9 | 0:17.2 | Meet your AI Voice Agent — your intelligent virtual receptionist that never gets tired. |
   | 0:18.7 | 0:31.0 | It answers calls 24/7, handles customer questions, books appointments and manages conversations automatically — so you never miss another opportunity. |
   | 0:33.8 | 0:39.3 | Save time, improve customer experience and focus on growing your business. |
   | 0:40.6 | 0:45.3 | Let AI handle the calls. You handle the growth. Get started today! |

3. **Music**: *Audio → Music*, search "upbeat corporate" or "inspiring technology". For an ad, use
   a track whose licence allows commercial use. Set it to about 15–20% volume and fade it out over
   the last second.
4. **Balance**: if the voice is hard to hear during the ringing in the first 10 seconds, lower the
   video clip's own volume to about 60%.
5. **Captions** (no-subtitles version only): *Text → Auto captions*, then read every caption and
   correct any mistakes.
6. **Export**: 1080p, 30 fps, MP4.

## Change it and record again

```powershell
node marketing/promo-video/server.mjs
```

Open http://localhost:5410 and click **Record MP4**. Keep the window in view while it records,
because the animation runs in real time. The file is saved to `out/`.

- `?t=12.5` shows a single moment, for checking a frame.
- `?brand=0` leaves the Frontly logo off the end card.
- The text on screen is in `index.html`: the subtitles in `SUBS`, the benefit labels in `CHIPS`,
  and the headlines in each scene function.

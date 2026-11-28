# Workflow engine — usage notes

Run a JSON workflow on one or many phones (`POST /api/workflow-tools/run`), validate it first with
`POST /api/workflow-tools/validate`, start from `GET /api/workflow-tools/templates/shopee-buy`.

## Ops
`open_app`, `force_stop`, `wait`, `think`, `tap`, `tap_text`, `tap_repeat`, `swipe`, `input_text`, `key`,
`wait_text`, `assert_text`, `assert_no_text`, `wait_until` (GMT+7).

## Which ops read the screen (and which do not)
| Reads the UI tree (`uiautomator dump`, ~0.5–1.5 s each) | Never reads the screen |
|---|---|
| `tap_text`, `wait_text`, `assert_text`, `assert_no_text`, `tap_repeat` **with** `untilText` | `tap`, `swipe`, `key`, `wait`, `think`, `wait_until`, `open_app`, `force_stop`, `input_text`, `tap_repeat` without `untilText` |

`uiautomator dump` can fail with `could not get idle state` on screens with constant animation (live video, flash-sale
banners). The engine treats a failed dump as "not found yet" and retries until `timeoutMs`, but on those screens prefer
fixed coordinates (`tap`, `tap_repeat` without `untilText`) and keep the dump-based steps for static screens
(login, cart, address, payment). Calling `uiautomator` repeatedly also spins up an accessibility connection on the phone;
keep dump-based steps few and far between during checkout.

## Safety rules enforced by the engine
* Any step that touches the phone first checks the Kill-Switch; a locked network pauses up to `lockWaitMs`, then the run fails.
* IP rotation pauses the run; it resumes at the interrupted step. A step marked `"idempotent": false` (e.g. *place order*)
  is never replayed automatically — the run stops and an alert asks for a manual check.
* `wait_until` fires within ~1 ms of the target (`leadMs` lets you start early to cover network latency).

## Input path
Taps / swipes / keys go through the scrcpy control socket (UHID touch screen), not `adb shell input`.
`input_text` uses `adb shell input text` only for plain ASCII; anything else (Vietnamese, emoji…) is pasted through the clipboard.

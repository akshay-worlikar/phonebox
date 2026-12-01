# Hermes Agent widget

[Back to PhoneBox](../README.md) · [User guide](GUIDE.md) · [Privacy](../PRIVACY.md)

The **Hermes Agent** widget gives the panel one-tap prompts for your own [Hermes Agent](https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server).
You write the prompts in the widget on the computer; tapping one asks Hermes once and shows the answer on the panel.

Hermes does **not** run on the phone, and neither does any new service. The phone sends the position of the prompt you
tapped to the PhoneBox agent on your computer, and the agent talks to the Hermes API server (`POST /v1/chat/completions`,
OpenAI-compatible, `stream: false`, one user message, no tools, no history). The address and the API key stay on the
computer. The feature is **off** until you turn it on and add the widget.

## Setup

1. **Hermes:** enable its API server on the machine that runs Hermes (see the
   [API server guide](https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server)), in `~/.hermes/.env`:
   ```
   API_SERVER_ENABLED=true
   API_SERVER_KEY=<a long random key you choose>
   # API_SERVER_HOST=0.0.0.0   # only if the computer running PhoneBox is another machine
   ```
   then start it with `hermes gateway`. By default it listens on `127.0.0.1:8642`, which suits Hermes and PhoneBox on
   the same computer.
2. **PhoneBox:** open **Settings › General › Hermes Agent**, enter the address (for example `http://127.0.0.1:8642`),
   the key and, if you changed it, the model name. Press **Test** (it asks for the model list; no prompt is sent), turn
   **Let the Hermes Agent widget ask Hermes** on and **Save**.
3. **Widget:** **Pages › Add widget › Web & data › Hermes Agent**. Write one prompt per line as
   `Button label=Prompt text`.

To disconnect, turn the switch off, or press **Remove connection** and **Save** (this clears the address and the key).
Removing the widget or turning its page off also stops it.

## What it can and cannot do

- Hermes runs **its own tools** (terminal, files, web, memory) to answer, as it does for any API client. PhoneBox cannot
  limit that. Point the widget at a Hermes profile that has only the tools you accept, and write prompts you are happy
  to have Hermes act on. PhoneBox itself never gives Hermes access to its controls, the phone or the computer, and does
  not run anything Hermes returns: the answer is shown as text.
- The phone cannot send its own text: only the prompts in the widget, picked by position.
- One question at a time. An answer is cut at 4000 characters. A tap is never retried automatically, because a Hermes
  run can have side effects; tap again if you want to ask again.
- The widget waits up to the agent's limit (**Give up after**, 60 seconds by default, at most 300).

## Network and security

- Use `https://` for anything beyond your own network. `http://` (the Hermes default) sends the key and your prompts
  unencrypted; that is acceptable only on the same computer or a network you trust. The agent does not follow
  redirects, so a redirect cannot carry the key to another host.
- Hermes documents `API_SERVER_KEY` as required for every deployment, and says its API gives access to its whole
  toolset, including terminal commands. Keep the key secret and never put it in the widget's prompts or titles.
- The key lives in the agent's settings file on the computer, like the Home Assistant token, and is never sent to the
  phone. Prompts, answers and the key are not logged.
- Over Wi-Fi the phone may use only the start, result and cancel requests of this widget; **Test** stays local.

## Battery

Nothing runs until you tap: no polling, timers, background service or wake lock for this feature. A question is one
start request and then result requests that the agent holds for up to 12 seconds, so a 60-second wait is about five
small requests on the connection PhoneBox already uses. Leaving the page, hiding the app or removing the widget stops
the question. Hermes' own compute cost is on the computer that runs it.

## Troubleshooting

| Message | What to check |
|---|---|
| Hermes is turned off in Settings › General | The switch is off, or the address is empty or not `http(s)://` (an invalid address switches it off on Save) |
| This Hermes widget is not on an enabled page | The widget's page is hidden |
| Could not reach Hermes | Hermes gateway not running, wrong host or port, `API_SERVER_HOST` still `127.0.0.1` while PhoneBox is on another machine, firewall |
| Hermes refused the key | `API_SERVER_KEY` and the key in PhoneBox differ |
| Hermes has no API server at this address | `API_SERVER_ENABLED=true` is missing, or the address has a wrong path |
| Hermes is busy; try again in a moment | Hermes' concurrent-run limit (HTTP 429) |
| Hermes did not answer in time | Raise **Give up after**, or use a shorter prompt |

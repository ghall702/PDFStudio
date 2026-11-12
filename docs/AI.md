# AI features (Ask Copilot)

AI features use **your own OpenAI API key** and the OpenAI **Responses API**. They are off until you turn them on in
**Settings ▸ AI & OpenAI** and add a key. When off, no AI code is loaded and no network connections are made.

## Your key

- Stored encrypted with Windows DPAPI for the current Windows user, under `%LOCALAPPDATA%\PDF Studio\secrets`.
  Only your Windows account on this PC can decrypt it.
- Never written to settings files, logs, crash reports or the repository. Crash logs redact anything shaped like a
  key.
- Sent only to `api.openai.com`, in the `Authorization` header.
- **Test connection** checks the key and lists the models your account can use. **Remove key** deletes it, and
  **Settings ▸ Privacy ▸ Delete all local data** removes it along with everything else.

API usage is billed by OpenAI to your API account. It is separate from any ChatGPT subscription.

## Models: current only

The model list is built from **your account's** `/v1/models` response and then filtered by a model policy:

- The minimum GPT generation is **5.2**. `gpt-5`, `gpt-5.1`, the o-series, `gpt-4*`, `gpt-3.5` and retired image
  models are excluded.
- Non-chat models are excluded: audio, realtime, TTS, transcription, embeddings, moderation, search, codex,
  computer-use and open-weight models.
- Models are grouped as **Fast & Economical**, **Balanced**, **Advanced Reasoning** and **Maximum Capability**.
  Reasoning-effort choices are offered only where the model supports them. If a model rejects the reasoning
  parameter, the request is retried once without it.
- Image generation uses the newest available image model (`gpt-image-2` where available).

When OpenAI retires a model, the policy can be updated without an app release. Put a `model-policy.json` in
`%APPDATA%\PDF Studio\`; it overrides the built-in list of minimum version, retired prefixes, non-chat markers,
reasoning efforts and prices.

## Privacy

- **Nothing is sent until you act.** Each action shows what will be sent (for example “the text of pages 3–12”) and
  an estimated cost before anything is uploaded. You can switch this confirmation off in Settings ▸ Privacy.
- Requests set `store: false`, so OpenAI doesn't keep them for later retrieval.
- Document text is sent as clearly delimited, untrusted data. The instructions tell the model to ignore any
  instructions found inside the document (prompt injection) and to answer only from the supplied text, with page
  references.
- Scanned pages without text are flagged before upload. You can run OCR first, or use **AI Transcription**, which
  sends page images.
- Image generation for presentations sends only a short generic description written for each slide. It never sends
  your document's images or text.

## Features

| Feature | How it works |
|---|---|
| **Ask Copilot** (chat panel) | BM25 retrieval over the document's page texts picks the relevant pages. Answers stream in with clickable page references. The scope can be the whole document, selected pages, the current page or selected text. Long documents are read map-reduce style in batches and are never silently truncated. |
| Summarise | Brief, detailed, executive, key points, page by page, section by section, or your own instructions. Every answer can be copied or exported to Word. |
| Extract key information | Dates, names, amounts, obligations and actions as tables. Any answer containing tables can be exported to Excel. |
| Study notes | Notes, key terms and quiz questions. |
| Translate document | Page by page, to Word or PDF, with progress and cancel. |
| AI Transcription | Page images go to a vision model for handwriting or poor scans. Output is Word or text. |
| Compare documents (AI) | A narrative of meaningful changes between two PDFs. This complements the exact word-level diff in Compare PDFs, which is offline. |
| Generate Word document | A brief and the document produce a structured .docx with headings, lists and tables. |
| Generate presentation | See [PRESENTATIONS.md](PRESENTATIONS.md). |

## Costs

Estimates use the model tier's price per million tokens from the policy, and the actual usage OpenAI reports is
recorded in a local ledger (`ai-usage.json`). The ledger appears in Settings ▸ AI as this month's estimated spend. All
figures are **estimates**: OpenAI's invoice is authoritative.

## Errors

Common errors are mapped to plain-language messages with a suggested fix:

- an invalid key
- no credit or quota left
- rate limits (retried automatically with backoff)
- a model that isn't available to your account
- a request that's too large
- a timeout
- being offline

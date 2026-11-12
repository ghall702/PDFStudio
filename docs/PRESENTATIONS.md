# AI presentation generator

To start it, open **Ask Copilot ▸ Generate Presentation**, or choose **Generate Presentation** on the Tools
dashboard. It turns a PDF into an editable PowerPoint deck. Text in the exported deck stays editable, and charts and
tables are native PowerPoint objects, not pictures.

## The wizard

1. **Purpose:** business, educational, training, academic, report, project update, conference, creative or custom,
   with an optional description.
2. **Audience:** primary school, secondary school, teachers, parents, business, university, general or custom.
   Language, complexity and tone adapt to the audience.
3. **Length and content:**
   - number of slides
   - text density: minimal, balanced or detailed
   - tone
   - 16:9 or 4:3
   - speaker notes: none, brief, detailed or a full script
   - structure: summarise and reorganise, follow the PDF, focus on selected pages, or your own instructions
   - source references: none, on the slides, in the notes, or a final references slide
4. **Design:**
   - a gallery of **12 templates**, each with live previews rendered by the real slide renderer: Minimal, Monochrome,
     Corporate Navy, Slate, Bright Classroom, Pastel Learning, Bold Colour, Editorial, Midnight, Infographic, Playful,
     Academic
   - one-click adjustments: more colourful, minimal, professional or playful
   - colour and font editors
   - **Generate a design with AI** from a description, such as “elegant navy and gold”. The generated colours are
     contrast-checked and corrected.
   - **Use my PowerPoint template:** import a .pptx or .potx. Its theme colours, fonts, slide masters and layouts are
     read, and slides are built on your layouts and placeholders.
5. **Images:** none, images from the PDF (stay on your PC), AI-generated, both, or recommended placement.
   - Choose a style and a maximum number of generated images.
   - The price per image is shown, and you confirm before images are generated.
6. **Outline:** a draft outline with titles, key points, layout, suggested visual and source pages. Edit, reorder, add
   or delete slides before any design work is done.
7. **Slides:** a gallery of rendered slides.
   - Click a slide to edit its title, bullets, columns, steps, numbers and notes, with a live preview.
   - You can change its layout, replace or generate its image, or regenerate it with instructions.
   - You can reorder or remove slides, and change the whole deck's design instantly.
8. **Check and export:** the deck is validated before export.

## Layouts

There are 18 layouts: title, section divider, agenda, key points, two columns, three cards, image and text, text and
image, full-bleed image, quote, timeline, process flow, **chart** (native, editable, with an embedded workbook),
**table** (native), big numbers, comparison, conclusion and references.

Content is laid out with real font measurement. Text is never shrunk below readable sizes; a slide that would
overflow is split into two.

## Validation

`DeckValidator` checks every slide by rendering it with the actual fonts:

- **Text:** text that doesn't fit its box, clipped titles, and words wider than their box.
- **Readability:** text below 14 pt, and colour contrast against WCAG thresholds.
- **Placement and images:** shapes beyond the slide edge, distorted image aspect ratios, and low-resolution images.
- **Charts and notes:** chart data mismatches, and missing speaker notes when notes were requested.
- **Fonts:** fonts not installed on this PC.

The saved file is then checked with the **Open XML SDK validator**. Issues are listed by slide, and clicking one opens
that slide in the editor.

## Output

- **Built-in designs:** a standard PresentationML package written by `PptxWriter`. It has a theme, a master and
  layouts; slides use real text boxes with bullets; charts are `c:chart` parts with an embedded `.xlsx`; tables are
  `a:tbl`; and speaker notes go in a notes master and notes slides.
- **Imported template:** `TemplateDeckWriter` builds a copy of your file. It removes the template's sample slides,
  keeps the masters, layouts and theme, and adds the new slides on the best-matching layout, filling the title and
  body placeholders.

## Verified

The automated tests check the following:

- every template composes, renders and validates without errors
- the PPTX output passes Open XML schema validation, including the chart, table, notes and image
- an imported LibreOffice template keeps its theme and layouts and validates
- AI slide JSON is parsed and repaired when malformed

Decks were also opened and rendered in LibreOffice Impress during development. Opening them in Microsoft PowerPoint
couldn't be done in the build environment; see [KNOWN-LIMITATIONS.md](KNOWN-LIMITATIONS.md).

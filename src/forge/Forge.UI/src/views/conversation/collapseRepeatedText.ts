// Generator summaries stored before the dispatcher fix (2026-12-04) hold every
// streamed message twice: the Copilot SDK sent it as deltas and then whole, and
// both were kept ("Next I'll check X.Next I'll check X."). This collapses a run
// of text that is immediately repeated, so those older summaries read once.

/** Shortest run treated as a repeated message; shorter repeats are left alone. */
const MIN_RUN = 12;
/** A repeated run must contain a word, so markdown rules and table borders are kept. */
const HAS_WORD = /[A-Za-z]{3}/;
/** The headings GeneratorSummaryExtractor stores the text after. */
const SUMMARY_HEADING = /#{2} (?:Iteration|Change|Plan) Summary\s*/i;

export function collapseRepeatedText(text: string): string {
  return collapseRuns(dropCutOffCopy(text));
}

/**
 * The stored summary is the text after the first summary heading, cut at 4000
 * characters. When the report was doubled, that is the report, the heading glued
 * on again ("…profile?## Iteration Summary"), then the start of the report again.
 * Keep the first copy.
 */
function dropCutOffCopy(text: string): string {
  const m = SUMMARY_HEADING.exec(text);
  if (!m || m.index === 0) return text;
  const copy = text.slice(m.index + m[0].length);
  return copy.length >= MIN_RUN && text.startsWith(copy) ? text.slice(0, m.index) : text;
}

function collapseRuns(text: string): string {
  const n = text.length;
  let out = '';
  let i = 0;
  while (i < n) {
    const run = repeatedRunAt(text, i);
    if (run === null) {
      out += text[i];
      i += 1;
      continue;
    }
    out += run;
    i += run.length;
    while (text.startsWith(run, i)) i += run.length;
  }
  return out;
}

/** The shortest run starting at `i` that is followed straight away by itself. */
function repeatedRunAt(text: string, i: number): string | null {
  if (text.length - i < 2 * MIN_RUN) return null;
  const head = text.slice(i, i + MIN_RUN);
  for (let j = text.indexOf(head, i + MIN_RUN); j !== -1 && 2 * j - i <= text.length; j = text.indexOf(head, j + 1)) {
    const run = text.slice(i, j);
    if (text.startsWith(run, j) && HAS_WORD.test(run)) return run;
  }
  return null;
}

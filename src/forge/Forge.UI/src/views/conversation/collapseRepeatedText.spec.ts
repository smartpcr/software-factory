// Text from the 7.4-e2e generator summaries (harness:DSH-M4, 2026-12-04), which
// stored every streamed message twice.

import { describe, expect, it } from 'vitest';
import { collapseRepeatedText } from './collapseRepeatedText';

describe('collapseRepeatedText', () => {
  it('keeps each doubled progress message once', () => {
    const doubled =
      'Adding a focused regression test and building:Adding a focused regression test and building:'
      + 'The test passes. Next I\'ll rebuild dsh and rerun MEDIA-3.The test passes. Next I\'ll rebuild dsh and rerun MEDIA-3.'
      + 'No tools at all.No tools at all.';

    expect(collapseRepeatedText(doubled)).toBe(
      'Adding a focused regression test and building:'
      + 'The test passes. Next I\'ll rebuild dsh and rerun MEDIA-3.'
      + 'No tools at all.',
    );
  });

  it('drops the cut-off second copy that follows a glued summary heading', () => {
    const report = 'All 14 rows still fail, so the work stays open.\n\n- **Next blocker:** is the agent preset or office tools missing from the sdk profile?';
    const stored = `${report}## Iteration Summary\n\n${report.slice(0, 60)}`;

    expect(collapseRepeatedText(stored)).toBe(report);
  });

  it('keeps text after a summary heading that is not a copy', () => {
    const text = 'Working through MEDIA-2 and MEDIA-3 first.\n## Iteration Summary\n\nAll 14 rows still fail.';

    expect(collapseRepeatedText(text)).toBe(text);
  });

  it('leaves short repeats alone', () => {
    expect(collapseRepeatedText('ok ok. Done.Done.')).toBe('ok ok. Done.Done.');
  });

  it('keeps a doubled multi-line report once', () => {
    const report = '## Iteration Summary\n\nAll 14 rows still fail, so the work stays open.\n- `f8d989bc` (product)\n';

    expect(collapseRepeatedText(report + report)).toBe(report);
  });

  it('leaves text without a repeat unchanged', () => {
    const text = 'The office.service error is gone but the request still has no tools. Next I\'ll inspect the request body.';

    expect(collapseRepeatedText(text)).toBe(text);
  });

  it('keeps markdown table borders and rules', () => {
    const table = '| a | b | c | d | e | f | g | h |\n|---|---|---|---|---|---|---|---|---|---|---|---|---|---|\n---------------------------------------------------\n';

    expect(collapseRepeatedText(table)).toBe(table);
  });
});

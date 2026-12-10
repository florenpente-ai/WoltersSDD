import { TestBed } from '@angular/core/testing';
import { PipelinePanel } from './pipeline-panel';

describe('Pipeline panel', () => {
  it.each([
    ['bronze_ingestion_not_found', 'The selected Bronze ingestion is unavailable.'],
    ['bronze_integrity_mismatch', 'The Bronze file did not pass the integrity check.'],
    ['silver_limit_exceeded', 'The file exceeds a Silver processing limit.'],
    ['silver_result_not_found', 'A required committed Silver result is unavailable.'],
    ['gold_limit_exceeded', 'The selection exceeds a Gold processing limit.'],
    ['unexpected_private_details', 'The API reported an activity failure.'],
  ])('maps activity code %s to safe text', (failureCode, message) => {
    const fixture = TestBed.createComponent(PipelinePanel);
    fixture.componentRef.setInput('canRun', true);
    fixture.componentRef.setInput('running', false);
    fixture.componentRef.setInput('error', null);
    fixture.componentRef.setInput('execution', {
      correlationId: 'pipeline-correlation', status: 'failed',
      activities: [
        { name: 'silver:test', type: 'silver', status: 'failed', failureCode },
        { name: 'gold', type: 'gold', status: 'blocked' },
      ],
    });
    fixture.detectChanges();
    const page: HTMLElement = fixture.nativeElement;
    expect(page.textContent).toContain(message);
    if (failureCode.startsWith('unexpected')) {
      expect(page.textContent).not.toContain(failureCode);
    } else {
      expect(page.textContent).toContain(failureCode);
    }
    expect(page.querySelector('.publication')).toBeNull();
  });

  it('shows mixed dispositions for completed activities in the order received', () => {
    const fixture = TestBed.createComponent(PipelinePanel);
    fixture.componentRef.setInput('canRun', true);
    fixture.componentRef.setInput('running', false);
    fixture.componentRef.setInput('error', null);
    fixture.componentRef.setInput('execution', {
      correlationId: 'pipeline-correlation', status: 'completed',
      activities: [
        { name: 'silver:old', type: 'silver', status: 'completed', publicationDisposition: 'replayed' },
        { name: 'silver:new', type: 'silver', status: 'completed', publicationDisposition: 'published' },
        { name: 'gold', type: 'gold', status: 'completed', publicationDisposition: 'published' },
      ],
    });
    fixture.detectChanges();
    const page: HTMLElement = fixture.nativeElement;
    expect([...page.querySelectorAll('.publication')].map(element => element.textContent?.trim()))
      .toEqual(['replayed', 'published', 'published']);
  });
});

/**
 * Feed filter tabs follow the manual application workflow: the user applies on the job site
 * with the autofill extension and moves the listing through its stages.
 * "all" is the default action list (new + shortlisted jobs still open to apply to).
 */
export const FEED_STAGE_TABS: Array<{ id: string; label: string }> = [
  { id: 'all', label: 'To apply' },
  { id: 'applied', label: 'Applied' },
  { id: 'rejected', label: 'Rejected' },
];

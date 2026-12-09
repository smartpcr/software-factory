// -----------------------------------------------------------------------
// <copyright file="WorkstreamPlanBanner.tsx" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

// Phase 114 — the workstream detail view says why a workstream was cancelled
// (e.g. a plan revision removed its stage) and marks an amend workstream,
// matching the badges on the phase board card.

import { cancelReasonLabel } from './planRevision';

interface Props {
  status?: string | null;
  cancelReason?: string | null;
  amendsWorkstreamId?: string | null;
}

export function WorkstreamPlanBanner({ status, cancelReason, amendsWorkstreamId }: Props) {
  if (status === 'cancelled' && cancelReason) {
    return (
      <div className="ws-cancel-banner" role="status">
        <span className="badge cancelled">cancelled</span>
        <span className="badge cancel-reason">
          {cancelReasonLabel(cancelReason)}
        </span>{' '}
        {cancelReason} Its branch, PR and history are kept.
      </div>
    );
  }

  if (amendsWorkstreamId) {
    return (
      <div className="ws-cancel-banner ws-amend-banner" role="note">
        <span className="badge amend">amend</span>
        Amends finished workstream <code>{amendsWorkstreamId}</code>: it implements only what a plan revision changed
        after that stage shipped. The finished workstream is left as it is.
      </div>
    );
  }

  return null;
}

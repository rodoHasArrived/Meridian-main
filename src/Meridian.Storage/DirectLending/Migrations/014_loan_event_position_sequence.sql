-- Migration: direct-lending / loan_event_position_sequence
-- Append-only: never rename or renumber applied migrations.
-- The migration runner owns the transaction.
-- The first 005 script numbers existing events from its own sequence. The second then points the
-- column default at loan_event_position_seq, which starts at 1, so a database that already held
-- events reused their positions and every new event failed on ux_loan_event_position.
-- Move the sequence past the highest stored position. It is never moved back, stored events are
-- not changed, and running this again does nothing.
lock table __SCHEMA__.loan_event in share row exclusive mode;

select setval('__SCHEMA__.loan_event_position_seq', stored.highest)
from (select max(event_position) as highest from __SCHEMA__.loan_event) stored,
     __SCHEMA__.loan_event_position_seq position_sequence
where stored.highest >= position_sequence.last_value;

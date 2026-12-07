# Cutover runbook

Use the [README commands](../README.md#run-from-a-clean-checkout) to start the lab, run the integration suite and invoke the rehearsal. The CLI executes the steps below in one session. Keep its output with the decision.

| Step | Operator action | Evidence to check |
| --- | --- | --- |
| 1. Baseline | Keep reads on SQL Server. Copy the source snapshot and save its Change Tracking version. | PostgreSQL commits the order rows and initial checkpoint together. |
| 2. Catch up | Apply changes from the saved version. | The checkpoint advances in the same transaction as the insert, update and delete. |
| 3. Pause and drain | Acquire the demo writer lock, finish the final catch-up and keep the lock through the reader decision. | The last source version equals the destination checkpoint. |
| 4. Decide | Compare both sets of order IDs, statuses and exact amounts. | **GO** requires a matching checkpoint and zero missing, extra or changed rows. Counts and totals serve as diagnostics. |
| 5. Repair and retry | On **NO-GO**, keep reads on SQL Server. Repair the listed target rows from the paused source and repeat the full check. | The seeded fault lists orders 101 and 103 while both totals remain 74.00. |
| 6. Switch and smoke test | On **GO**, select PostgreSQL using the reader role and read the final order list. | Orders 101, 103 and 104 appear. Order 103 is shipped and deleted order 102 is absent. |
| 7. Fallback | Point the reader back to SQL Server and verify the same list. Release the writer lock. | The CLI reports the source reader and confirms writes resumed. |

If a transfer is interrupted before commit, retry from the last saved checkpoint. If the checkpoint is outside the valid Change Tracking range, keep the reader on SQL Server and rebuild the baseline in a fresh target. If verification fails after switching, use SQL Server for reads. PostgreSQL has accepted no application writes to merge back.

The demo ends on SQL Server after proving fallback. Review [the captured run](reconciliation.txt) before removing the lab containers.

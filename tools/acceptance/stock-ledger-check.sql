-- Read-only consistency check for the stock ledger and its synchronization index.
-- A depleted lot is deliberately kept, so its SKU can still synchronize as zero.
\set ON_ERROR_STOP on
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '30s';
WITH lot_totals AS (
  SELECT l.warehouse_id, l.product_id, l.id, l.receipt_id,
         COALESCE(sum(m.quantity_milli), 0) AS quantity,
         count(m.document_id) AS movements,
         count(*) FILTER (WHERE m.quantity_milli>0 AND (
             (l.transferred_from_lot_id IS NULL AND m.document_id=l.receipt_id)
             OR (l.transferred_from_lot_id IS NOT NULL AND source.kind='transfer'
                 AND EXISTS (SELECT 1 FROM inventory_movement sent
                      WHERE sent.document_id=m.document_id AND sent.lot_id=l.transferred_from_lot_id
                        AND sent.quantity_milli=-m.quantity_milli))
         )) AS opening
    FROM inventory_lot l LEFT JOIN inventory_movement m ON m.lot_id=l.id
    LEFT JOIN inventory_document source ON source.id=m.document_id
   GROUP BY l.id
), ledger_keys AS (
  SELECT warehouse_id, product_id, sum(quantity) AS quantity
    FROM lot_totals GROUP BY warehouse_id, product_id
), missing_sync AS (
  SELECT l.warehouse_id, l.product_id FROM ledger_keys l
    LEFT JOIN inventory_stock_change c USING (warehouse_id, product_id)
   WHERE c.product_id IS NULL
), extra_sync AS (
  SELECT c.warehouse_id, c.product_id FROM inventory_stock_change c
    LEFT JOIN ledger_keys l USING (warehouse_id, product_id)
   WHERE l.product_id IS NULL
), bad_reversal AS (
  SELECT r.id
    FROM inventory_document r
    JOIN inventory_movement before ON before.document_id=r.reverses
    LEFT JOIN inventory_movement after ON after.document_id=r.id AND after.lot_id=before.lot_id
   WHERE before.quantity_milli IS DISTINCT FROM -after.quantity_milli
  UNION
  SELECT r.id FROM inventory_document r
    JOIN inventory_movement after ON after.document_id=r.id
    LEFT JOIN inventory_movement before ON before.document_id=r.reverses AND before.lot_id=after.lot_id
   WHERE r.reverses IS NOT NULL AND before.document_id IS NULL
)
SELECT (SELECT count(*) FROM lot_totals) AS lots,
       (SELECT count(*) FROM ledger_keys WHERE quantity=0) AS zero_stock_keys,
       (SELECT count(*) FROM lot_totals WHERE quantity<0) AS negative_lots,
       (SELECT count(*) FROM lot_totals WHERE movements=0 OR opening<>1) AS lots_without_one_source,
       (SELECT count(*) FROM missing_sync) AS missing_sync_keys,
       (SELECT count(*) FROM extra_sync) AS extra_sync_keys,
       (SELECT count(*) FROM bad_reversal) AS incorrect_reversals
  \gset
\echo lots=:lots zero_stock_keys=:zero_stock_keys negative_lots=:negative_lots lots_without_one_source=:lots_without_one_source missing_sync_keys=:missing_sync_keys extra_sync_keys=:extra_sync_keys incorrect_reversals=:incorrect_reversals
SELECT :negative_lots + :lots_without_one_source + :missing_sync_keys + :extra_sync_keys + :incorrect_reversals = 0 AS clean
  \gset
-- With ON_ERROR_STOP, a violated invariant yields a nonzero psql exit status.
\if :clean
ROLLBACK;
\else
DO $$ BEGIN RAISE EXCEPTION 'Stock ledger and synchronization index do not agree'; END $$;
\endif

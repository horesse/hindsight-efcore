-- @AsOfUtc='2026-01-01T09:00:00.0000000+00:00' (DbType = DateTime)
SELECT p.id, p.status
FROM policies_history AS p
WHERE p.valid_from <= @AsOfUtc AND p.valid_to > @AsOfUtc AND hindsight_history_retained('Hindsight.IntegrationTests.HistoryRetentionTests+Policy#History', @AsOfUtc) AND p.status = 'Active'
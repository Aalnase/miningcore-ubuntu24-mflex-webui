\if :{?miningcore_role}
\else
\set miningcore_role miningcore
\endif
BEGIN;

SET ROLE :"miningcore_role";

CREATE TABLE shares
(
	poolid TEXT NOT NULL,
	blockheight BIGINT NOT NULL,
	difficulty DOUBLE PRECISION NOT NULL,
	networkdifficulty DOUBLE PRECISION NOT NULL,
	miner TEXT NOT NULL,
	worker TEXT NULL,
	useragent TEXT NULL,
	ipaddress TEXT NOT NULL,
    source TEXT NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_SHARES_POOL_MINER on shares(poolid, miner);
CREATE INDEX IDX_SHARES_POOL_CREATED ON shares(poolid, created);
CREATE INDEX IDX_SHARES_POOL_MINER_DIFFICULTY on shares(poolid, miner, difficulty);

CREATE TABLE blocks
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	blockheight BIGINT NOT NULL,
	networkdifficulty DOUBLE PRECISION NOT NULL,
	status TEXT NOT NULL,
    type TEXT NULL,
    confirmationprogress FLOAT NOT NULL DEFAULT 0,
	effort FLOAT NULL,
        minereffort FLOAT NULL,
	transactionconfirmationdata TEXT NOT NULL,
	miner TEXT NULL,
	reward decimal(28,12) NULL,
    source TEXT NULL,
    hash TEXT NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_BLOCKS_POOL_BLOCK_STATUS on blocks(poolid, blockheight, status);
CREATE INDEX IDX_BLOCKS_POOL_BLOCK_TYPE on blocks(poolid, blockheight, type);

CREATE TABLE balances
(
	poolid TEXT NOT NULL,
	address TEXT NOT NULL,
	amount decimal(28,12) NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL,

	primary key(poolid, address)
);

CREATE TABLE balance_changes
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	address TEXT NOT NULL,
	amount decimal(28,12) NOT NULL DEFAULT 0,
	usage TEXT NULL,
    tags text[] NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_BALANCE_CHANGES_POOL_ADDRESS_CREATED on balance_changes(poolid, address, created desc);
CREATE INDEX IDX_BALANCE_CHANGES_POOL_TAGS on balance_changes USING gin (tags);

CREATE TABLE miner_settings
(
	poolid TEXT NOT NULL,
	address TEXT NOT NULL,
	paymentthreshold decimal(28,12) NOT NULL,
	created TIMESTAMPTZ NOT NULL,
	updated TIMESTAMPTZ NOT NULL,

	primary key(poolid, address)
);

CREATE TABLE payments
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	coin TEXT NOT NULL,
	address TEXT NOT NULL,
	amount decimal(28,12) NOT NULL,
	transactionconfirmationdata TEXT NOT NULL,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_PAYMENTS_POOL_COIN_WALLET on payments(poolid, coin, address);

CREATE TABLE poolstats
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	connectedminers INT NOT NULL DEFAULT 0,
	poolhashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	sharespersecond DOUBLE PRECISION NOT NULL DEFAULT 0,
	networkhashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	networkdifficulty DOUBLE PRECISION NOT NULL DEFAULT 0,
	lastnetworkblocktime TIMESTAMPTZ NULL,
    blockheight BIGINT NOT NULL DEFAULT 0,
    connectedpeers INT NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_POOLSTATS_POOL_CREATED on poolstats(poolid, created);

CREATE TABLE minerstats
(
	id BIGSERIAL NOT NULL PRIMARY KEY,
	poolid TEXT NOT NULL,
	miner TEXT NOT NULL,
	worker TEXT NOT NULL,
	hashrate DOUBLE PRECISION NOT NULL DEFAULT 0,
	sharespersecond DOUBLE PRECISION NOT NULL DEFAULT 0,
	created TIMESTAMPTZ NOT NULL
);

CREATE INDEX IDX_MINERSTATS_POOL_CREATED on minerstats(poolid, created);
CREATE INDEX IDX_MINERSTATS_POOL_MINER_CREATED on minerstats(poolid, miner, created);
CREATE INDEX IDX_MINERSTATS_POOL_MINER_WORKER_CREATED_HASHRATE on minerstats(poolid,miner,worker,created desc,hashrate);

CREATE TABLE auxpow_candidates
(
    id BIGSERIAL NOT NULL PRIMARY KEY,
    operationkey TEXT NOT NULL UNIQUE,
    poolid TEXT NOT NULL,
    parentnetworkid TEXT NOT NULL,
    parentdaemonid TEXT NOT NULL,
    auxiliarychain TEXT NOT NULL,
    auxiliarychainid INTEGER NOT NULL CHECK(auxiliarychainid > 0),
    auxiliarynetworkid TEXT NOT NULL,
    auxiliarydaemonid TEXT NOT NULL,
    blockhash TEXT NOT NULL,
    parentblockhash TEXT NOT NULL,
    auxpowpayload TEXT NOT NULL,
    auxpowpayloadhash TEXT NOT NULL,
    coinbasevalue BIGINT NOT NULL,
    rewardsnapshot JSONB NOT NULL,
    rewardsnapshotkey TEXT NOT NULL,
    status TEXT NOT NULL CONSTRAINT auxpow_candidates_status_check
        CHECK(status IN ('prepared', 'accepted', 'rejected', 'unknown')),
    claimowner TEXT NULL,
    claimexpires TIMESTAMPTZ NULL,
    claimgeneration BIGINT NOT NULL DEFAULT 0 CHECK(claimgeneration >= 0),
    created TIMESTAMPTZ NOT NULL,
    updated TIMESTAMPTZ NOT NULL,
    CONSTRAINT auxpow_candidates_operationkey_consistent CHECK(
        operationkey = octet_length(poolid)::text || ':' || poolid ||
            octet_length(parentnetworkid)::text || ':' || parentnetworkid ||
            octet_length(parentdaemonid)::text || ':' || parentdaemonid ||
            octet_length(auxiliarychain)::text || ':' || auxiliarychain ||
            octet_length(auxiliarychainid::text)::text || ':' || auxiliarychainid::text ||
            octet_length(auxiliarynetworkid)::text || ':' || auxiliarynetworkid ||
            octet_length(auxiliarydaemonid)::text || ':' || auxiliarydaemonid ||
            octet_length(blockhash)::text || ':' || blockhash ||
            octet_length(parentblockhash)::text || ':' || parentblockhash ||
            octet_length(auxpowpayloadhash)::text || ':' || auxpowpayloadhash ||
            octet_length(coinbasevalue::text)::text || ':' || coinbasevalue::text ||
            octet_length(rewardsnapshotkey)::text || ':' || rewardsnapshotkey),
    CONSTRAINT auxpow_candidates_rewardsnapshotkey_consistent CHECK(
        rewardsnapshotkey =
            octet_length(rewardsnapshot->>'Mode')::text || ':' || (rewardsnapshot->>'Mode') ||
            octet_length(COALESCE(rewardsnapshot->>'FbAddress', ''))::text || ':' ||
                COALESCE(rewardsnapshot->>'FbAddress', '') ||
            octet_length(COALESCE(rewardsnapshot->>'ParentMflexAddress', ''))::text || ':' ||
                COALESCE(rewardsnapshot->>'ParentMflexAddress', '')),
    CONSTRAINT auxpow_candidates_claim_consistent CHECK(
        (claimowner IS NULL AND claimexpires IS NULL) OR
        (claimowner IS NOT NULL AND claimexpires IS NOT NULL AND status IN ('prepared', 'unknown')))
);

CREATE INDEX IDX_AUXPOW_CANDIDATES_POOL_CREATED ON auxpow_candidates(poolid, created DESC);
CREATE INDEX IDX_AUXPOW_CANDIDATES_RECOVERY ON auxpow_candidates(poolid, status, claimexpires, updated)
    WHERE status IN ('prepared', 'unknown');
CREATE UNIQUE INDEX IF NOT EXISTS UQ_AUXPOW_CANDIDATES_POOL_ACTIVE_BLOCK
    ON auxpow_candidates(poolid, blockhash)
    WHERE status IN ('prepared', 'unknown', 'accepted');

CREATE TABLE payout_worker_cycles
(
    singleton SMALLINT NOT NULL PRIMARY KEY CHECK(singleton = 1),
    cycleid BIGINT NOT NULL CHECK(cycleid >= 0),
    started TIMESTAMPTZ NULL,
    completed TIMESTAMPTZ NULL,
    observedpoolids TEXT[] NULL,
    CHECK(completed IS NULL OR (started IS NOT NULL AND completed >= started)),
    CONSTRAINT payout_worker_cycles_observed_complete
        CHECK(completed IS NULL OR observedpoolids IS NOT NULL),
    CONSTRAINT payout_worker_cycles_observed_nonnull
        CHECK(observedpoolids IS NULL OR array_position(observedpoolids, NULL) IS NULL)
);
INSERT INTO payout_worker_cycles(singleton, cycleid) VALUES (1, 0);

CREATE TABLE payout_outbox
(
    id BIGSERIAL NOT NULL PRIMARY KEY,
    batchkey TEXT NOT NULL UNIQUE,
    sourcekey TEXT NOT NULL,
    poolid TEXT NOT NULL,
    coin TEXT NOT NULL,
    outputs JSONB NOT NULL,
    reservations JSONB NOT NULL,
    paymentgeneration TEXT NOT NULL,
    networkid TEXT NOT NULL,
    daemonid TEXT NOT NULL,
    walletid TEXT NOT NULL,
    status TEXT NOT NULL CONSTRAINT payout_outbox_status_check
        CHECK(status IN ('prepared', 'broadcasting', 'broadcast', 'completed', 'unknown', 'failed', 'identity_mismatch', 'abandoned')),
    transactionid TEXT NULL,
    candidatetransactionid TEXT NULL,
    claimowner TEXT NULL,
    claimfencing BIGINT NOT NULL DEFAULT 0,
    claimexpires TIMESTAMPTZ NULL,
    created TIMESTAMPTZ NOT NULL,
    updated TIMESTAMPTZ NOT NULL,
    CONSTRAINT payout_outbox_networkid_check CHECK(networkid ~ '^[0-9a-f]{64}$'),
    CONSTRAINT payout_outbox_daemonid_check CHECK(daemonid ~ '^[0-9a-f]{64}$'),
    CONSTRAINT payout_outbox_walletid_check CHECK(walletid ~ '^[0-9a-f]{64}$'),
    CONSTRAINT payout_outbox_paymentgeneration_check CHECK(paymentgeneration ~ '^[0-9a-f]{64}$'),
    CONSTRAINT payout_outbox_claimowner_check CHECK(claimowner IS NULL OR claimowner ~ '^[0-9a-f]{64}$'),
    CONSTRAINT payout_outbox_claimfencing_check CHECK(claimfencing >= 0),
    CONSTRAINT payout_outbox_claim_pair_check CHECK((claimowner IS NULL) = (claimexpires IS NULL)),
    CONSTRAINT payout_outbox_broadcasting_claim_check
        CHECK(status <> 'broadcasting' OR (claimowner IS NOT NULL AND claimexpires IS NOT NULL AND claimfencing > 0)),
    CONSTRAINT payout_outbox_reservations_check
        CHECK(jsonb_typeof(reservations) = 'array' AND jsonb_array_length(reservations) > 0),
    CONSTRAINT payout_outbox_transactionid_check
        CHECK(transactionid IS NULL OR transactionid ~ '^[0-9a-f]{64}$'),
    CONSTRAINT payout_outbox_candidate_transactionid_check
        CHECK(candidatetransactionid IS NULL OR candidatetransactionid ~ '^[0-9a-f]{64}$'),
    CONSTRAINT payout_outbox_candidate_state_check
        CHECK(candidatetransactionid IS NULL OR status IN ('broadcasting', 'unknown')),
    CONSTRAINT payout_outbox_transaction_state_check
        CHECK((status IN ('broadcast', 'completed')) = (transactionid IS NOT NULL))
);

CREATE INDEX IDX_PAYOUT_OUTBOX_POOL_CREATED ON payout_outbox(poolid, created DESC);
CREATE INDEX IDX_PAYOUT_OUTBOX_STATUS_UPDATED ON payout_outbox(status, updated);
CREATE UNIQUE INDEX UQ_PAYOUT_OUTBOX_POOL_OPEN ON payout_outbox(poolid)
    WHERE status IN ('prepared', 'broadcasting', 'broadcast', 'unknown', 'failed', 'identity_mismatch');

CREATE TABLE payout_outbox_reconciliation_audit
(
    id BIGSERIAL NOT NULL PRIMARY KEY,
    batchkey TEXT NOT NULL CONSTRAINT payout_outbox_reconciliation_audit_batchkey_fkey
        REFERENCES payout_outbox(batchkey),
    action TEXT NOT NULL CONSTRAINT payout_outbox_reconciliation_action_check
        CHECK(action IN ('attach-verified-broadcast', 'abandon-ambiguous-broadcast')),
    previousstatus TEXT NOT NULL CONSTRAINT payout_outbox_reconciliation_previousstatus_check
        CHECK(previousstatus IN ('broadcasting', 'unknown', 'failed')),
    previousupdated TIMESTAMPTZ NOT NULL,
    transactionid TEXT NULL CONSTRAINT payout_outbox_reconciliation_transactionid_check
        CHECK(transactionid ~ '^[0-9a-f]{64}$'),
    proof TEXT NOT NULL CONSTRAINT payout_outbox_reconciliation_proof_check
        CHECK(char_length(btrim(proof)) > 0),
    requestsha256 TEXT NOT NULL CONSTRAINT payout_outbox_reconciliation_requestsha256_check
        CHECK(requestsha256 ~ '^[0-9a-f]{64}$'),
    actor TEXT NOT NULL CONSTRAINT payout_outbox_reconciliation_actor_check
        CHECK(char_length(btrim(actor)) > 0),
    riskaccepted BOOLEAN NOT NULL,
    created TIMESTAMPTZ NOT NULL DEFAULT now(),
    CONSTRAINT payout_outbox_reconciliation_action_transaction_check
        CHECK((action = 'attach-verified-broadcast') = (transactionid IS NOT NULL)),
    CONSTRAINT payout_outbox_reconciliation_risk_check
        CHECK(riskaccepted = (action = 'abandon-ambiguous-broadcast'))
);

CREATE INDEX IDX_PAYOUT_OUTBOX_RECONCILIATION_AUDIT_BATCHKEY
    ON payout_outbox_reconciliation_audit(batchkey, created DESC);

COMMIT;

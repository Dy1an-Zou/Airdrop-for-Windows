/* SPDX-License-Identifier: GPL-3.0-or-later */
#include "schedule.h"
#include "slot_policy.h"
#include "version.h"

/* Explicit fixed-channel trial. The supervisor starts a new radio generation
 * and verifies its reported channel before a transfer is attempted. */
static int fixed_trial;
void winawdl_trial_fixed_channel(int enabled) { fixed_trial = enabled; }

int winawdl_peer_slots(const struct awdl_state *state, const struct ether_addr *target,
                       uint64_t now, int *slots6, int *slots149) {
    struct awdl_peer *peer = NULL;
    *slots6 = *slots149 = 0;
    if (awdl_peer_get(state->peers.peers, target, &peer) != PEERS_OK ||
        !peer || !peer->is_valid || !peer->has_sequence || now < peer->last_update ||
        now - peer->last_update >= state->peers.timeout)
        return 0;
    for (int i = 0; i < AWDL_CHANSEQ_LENGTH; ++i) {
        int channel = awdl_chan_num(peer->sequence[i], peer->sequence_enc);
        if (channel == 6) ++*slots6;
        if (channel == 149) ++*slots149;
    }
    return 1;
}

// Sum only live, validated schedules. Count reachable peers first; a Mac
// advertising many slots must not strand an iPhone that only shares channel 6.
int winawdl_windows(const struct awdl_state *state, uint64_t now, struct channel_windows *windows) {
    *windows = (struct channel_windows){0};
    awdl_peers_it_t it = awdl_peers_it_new(state->peers.peers);
    if (!it) return 0;
    struct awdl_peer *peer;
    while (awdl_peers_it_next(it, &peer) == PEERS_OK) {
        int low, high;
        if (!winawdl_peer_slots(state, &peer->addr, now, &low, &high)) continue;
        windows->peers6 += low != 0;
        windows->peers149 += high != 0;
        windows->slots6 += low;
        windows->slots149 += high;
        if (peer->devclass == AWDL_DEVCLASS_IOS) {
            windows->mobile6 += low;
            windows->mobile149 += high;
        }
    }
    awdl_peers_it_free(it);
    return 1;
}

// Called once per two-second observation, on the same thread as host I/O.
// No cached choice may survive a transfer, long sleep or lost observations.
int winawdl_choose(struct channel_watch *watch, const struct channel_windows *w,
                   int current, uint64_t now, int busy) {
    if (now < watch->observed || now - watch->observed > 5000000)
        watch->samples = 0;
    watch->observed = now;
    if (busy || (current != 6 && current != 149)) {
        watch->samples = 0;
        return 0;
    }
    if (current == 149 && w->peers149) watch->verifying = 0;
    const int lost = current == 149 && !w->peers149;
    int candidate = current;
    if (lost) candidate = 6;
    else if (w->peers6 != w->peers149) candidate = w->peers6 > w->peers149 ? 6 : 149;
    else if (w->mobile6 != w->mobile149) candidate = w->mobile6 > w->mobile149 ? 6 : 149;
    else if (w->slots6 != w->slots149) candidate = w->slots6 > w->slots149 ? 6 : 149;
    if (candidate == current || (now < watch->not_before && (!lost || watch->refused))) {
        watch->samples = 0;
        return 0;
    }
    if (watch->pending != candidate) {
        watch->pending = candidate;
        watch->samples = 0;
    }
    if (++watch->samples < (lost ? 3u : 2u)) return 0;
    watch->samples = 0;
    return candidate;
}

// Only the confirmed operating channel is advertised. A failed transition
// or an unreachable new band gets a full minute of backoff.
void winawdl_applied(struct channel_watch *watch, struct awdl_state *state, int channel,
                     uint64_t now, int accepted) {
    watch->samples = 0;
    watch->refused = !accepted || (channel != 6 && channel != 149);
    watch->not_before = now + ((watch->refused || watch->verifying) ? 60000000u : 10000000u);
    if (watch->refused) return;
    watch->verifying = channel == 149;
    struct awdl_chan next = channel == 6 ? CHAN_OPCLASS_6 : CHAN_OPCLASS_149;
    state->channel.master = state->channel.current = next;
    awdl_chanseq_init_static(state->channel.sequence, &next);
}

/* A channel-6 social visit may last only the first 16-TU AW of a 64-TU
 * slot. The legacy multicast guard excludes that whole visit. Keep the
 * shorter 3-TU guard on this fixed radio, including its trailing retry;
 * other channel configurations retain OWL's original multicast timing. */
int winawdl_multicast_guard(const struct awdl_state *state) {
    return state->channel.enc == AWDL_CHAN_ENC_OPCLASS &&
           awdl_chan_num(state->channel.master, AWDL_CHAN_ENC_OPCLASS) == 6
               ? AWDL_UNICAST_GUARD_TU : AWDL_MULTICAST_GUARD_TU;
}

/* This backend remains on channel 6. Advertise its own availability in
 * every slot; intersecting with a peer can erase slot 0, which Apple's
 * channel-update parser rejects. Peer overlap still gates actual TX below. */
static void advertise_fixed_channel(struct awdl_state *state) {
    if (state->channel.enc == AWDL_CHAN_ENC_OPCLASS &&
        (fixed_trial || awdl_chan_num(state->channel.master, AWDL_CHAN_ENC_OPCLASS) == 6))
        awdl_chanseq_init_static(state->channel.sequence, &state->channel.master);
}

int winawdl_init_full_action_frame(uint8_t *buf, struct awdl_state *state,
                                 struct ieee80211_state *wifi, enum awdl_action_type type) {
    advertise_fixed_channel(state);
    return awdl_init_full_action_frame(buf, state, wifi, type);
}

/* A fixed channel-6 backend cannot reach a peer's primary-channel multicast
 * slots. R3/R4 peer captures advertise channel 6 only in slot 8, while OWL's
 * legacy multicast predicate permits only slots 0/10. Use an overlapping
 * advertised availability window; core.c applies the selected guard.
 * This is an interoperability candidate, not proof that Apple accepts it. */
int winawdl_is_multicast_eaw(const struct awdl_state *state, uint64_t now) {
    if (state->channel.enc != AWDL_CHAN_ENC_OPCLASS ||
        (!fixed_trial && awdl_chan_num(state->channel.master, AWDL_CHAN_ENC_OPCLASS) != 6))
        return awdl_is_multicast_eaw(state, now);

    int known = 0, overlaps = 0;
    struct awdl_peer *peer;
    awdl_peers_it_t it = awdl_peers_it_new(state->peers.peers);
    if (!it)
        return 0;
    while (awdl_peers_it_next(it, &peer) == PEERS_OK) {
        if (!peer->is_valid || now < peer->last_update ||
            now - peer->last_update >= state->peers.timeout)
            continue;
        known = 1;
        if (awdl_same_channel_as_peer(state, now, peer))
            overlaps = 1;
    }
    awdl_peers_it_free(it);
    return known ? overlaps : awdl_is_multicast_eaw(state, now);
}

/* SPDX-License-Identifier: GPL-3.0-or-later */
#include <stdarg.h>
#include <stdio.h>
#include <string.h>
#include "schedule.h"
#include "slot_policy.h"
#include "version.h"

int winawdl_is_multicast_eaw(const struct awdl_state *, uint64_t);
int __wrap_log_log(int level, const char *file, int line, const char *fmt, ...) {
    (void)level; (void)file; (void)line; (void)fmt;
    return 0;
}
static int failures, checks;
static void expect(int ok, const char *why) {
    ++checks;
    if (!ok) { ++failures; printf("FAIL %s\n", why); }
}
int main(void) {
    struct awdl_state state;
    memset(&state, 0, sizeof(state));
    const uint64_t origin = 1000000, now = origin + 32 * 1024;
    awdl_sync_state_init(&state.sync, origin);
    state.channel.enc = AWDL_CHAN_ENC_OPCLASS;
    state.channel.master = CHAN_OPCLASS_6;
    awdl_chanseq_init_static(state.channel.sequence, &CHAN_OPCLASS_6);
    awdl_peer_state_init(&state.peers);
    state.sync.aw_counter = 0;
    expect(winawdl_is_multicast_eaw(&state, now), "no peer retains discovery fallback");
    const struct ether_addr addr = {{2, 3, 4, 5, 6, 7}};
    awdl_peer_add(state.peers.peers, &addr, origin, NULL, NULL);
    struct awdl_peer *peer = NULL;
    awdl_peer_get(state.peers.peers, &addr, &peer);
    peer->is_valid = 1;
    // Channel sequence captured from a real peer in transfer-r3/r4.
    const uint8_t sequence[16] = {36,0,149,0,0,0,0,0,6,0,149,0,0,0,0,0};
    for (int i = 0; i < 16; ++i) peer->sequence[i].opclass.chan_num = sequence[i];
    expect(!winawdl_is_multicast_eaw(&state, now), "slot0 peer on36 is not reachable on6");
    state.sync.aw_counter = 40;
    expect(!winawdl_is_multicast_eaw(&state, now), "slot10 peer on149 is not reachable on6");
    state.sync.aw_counter = 32;
    expect(winawdl_is_multicast_eaw(&state, now), "slot8 shares advertised channel6");
    expect(awdl_can_send_in(&state, now, AWDL_MULTICAST_GUARD_TU) == 0,
           "shared-window middle passes unchanged core guard");
    expect(awdl_can_send_in(&state, origin + 1024, AWDL_MULTICAST_GUARD_TU) > 0,
           "shared-window leading edge still requires guard");
    peer->is_valid = 0;
    expect(!winawdl_is_multicast_eaw(&state, now), "incomplete peer cannot enable extra slot");
    peer->is_valid = 1;
    state.peers.timeout = 1;
    expect(!winawdl_is_multicast_eaw(&state, now), "stale peer cannot enable extra slot");
    state.peers.timeout = 2000000;
    awdl_chanseq_init_static(state.channel.sequence, &CHAN_OPCLASS_44);
    state.channel.master = CHAN_OPCLASS_44;
    expect(!winawdl_is_multicast_eaw(&state, now), "other configurations retain upstream policy");
    state.sync.aw_counter = 40;
    expect(winawdl_is_multicast_eaw(&state, now), "legacy slot10 remains for other configurations");
    int social, selected;
    const struct ether_addr other = {{2, 3, 4, 5, 6, 8}};
    peer->sequence_enc = AWDL_CHAN_ENC_OPCLASS;
    expect(!winawdl_peer_slots(&state, &other, now, &social, &selected), "only target is eligible");
    expect(!winawdl_peer_slots(&state, &addr, now, &social, &selected), "missing schedule is ineligible");
    peer->has_sequence = 1;
    expect(winawdl_peer_slots(&state, &addr, now, &social, &selected) &&
           social == 1 && selected == 2, "count the selected peer's real slots");
    peer->sequence[2].opclass.chan_num = 100;
    expect(winawdl_peer_slots(&state, &addr, now, &social, &selected) && social == selected, "equal measured overlap on a tie");
    expect(!winawdl_peer_slots(&state, &addr, origin+state.peers.timeout, &social, &selected), "ignore expired peer");
    struct channel_windows w;
    struct channel_watch watch = {0};
    const uint64_t second = 1000000;
    peer->devclass = AWDL_DEVCLASS_MACOS;
    peer->sequence[2] = CHAN_OPCLASS_149;
    expect(winawdl_windows(&state, now, &w) && w.peers6 == 1 && w.peers149 == 1 &&
           w.slots6 == 1 && w.slots149 == 2, "observe unconfigured Mac on both channels");
    expect(!winawdl_choose(&watch, &w, 6, now, 0), "one sample cannot retune");
    expect(!winawdl_choose(&watch, &w, 6, now+2*second, 1), "active transfer vetoes retune");
    expect(!winawdl_choose(&watch, &w, 6, now+4*second, 0), "transfer clears pending votes");
    expect(!winawdl_choose(&watch, &w, 6, now+12*second, 0), "do not reuse a pre-sleep sample");
    expect(winawdl_choose(&watch, &w, 6, now+14*second, 0)==149, "confirmed coverage chooses 149");
    state.channel.master = state.channel.current = CHAN_OPCLASS_6;
    winawdl_applied(&watch, &state, 149, now+14*second, 0);
    expect(state.channel.master.opclass.chan_num==6 && state.channel.current.opclass.chan_num==6,
           "a denied switch cannot change the operating channel");
    expect(!winawdl_choose(&watch, &w, 6, now+30*second, 0) &&
           !winawdl_choose(&watch, &w, 6, now+32*second, 0), "do not keep retrying a refused channel");
    winawdl_applied(&watch, &state, 149, now+80*second, 1);
    expect(state.channel.master.opclass.chan_num==149 && state.channel.current.opclass.chan_num==149 &&
           state.channel.sequence[0].opclass.chan_num==149 && state.channel.sequence[15].opclass.chan_num==149,
           "advertised slots follow only a confirmed change");
    expect(!winawdl_choose(&watch, &w, 149, now+82*second, 0) && !watch.verifying,
           "a live peer confirms new band reachability");
    awdl_peer_add(state.peers.peers, &other, origin, NULL, NULL);
    struct awdl_peer *phone;
    awdl_peer_get(state.peers.peers, &other, &phone);
    phone->devclass = AWDL_DEVCLASS_IOS;
    phone->sequence_enc = AWDL_CHAN_ENC_OPCLASS;
    phone->has_sequence = phone->is_valid = 1;
    awdl_chanseq_init_static(phone->sequence, &CHAN_OPCLASS_6);
    expect(winawdl_windows(&state, now, &w) && w.peers6 == 2 && w.peers149 == 1 && w.mobile6 == 16,
           "new mobile peer counts without a preconfigured address");
    expect(!winawdl_choose(&watch, &w, 149, now+84*second, 0) &&
           !winawdl_choose(&watch, &w, 149, now+86*second, 0), "hold band during cooldown");
    expect(!winawdl_choose(&watch, &w, 149, now+90*second, 0) &&
           winawdl_choose(&watch, &w, 149, now+92*second, 0)==6, "do not strand a 6-only phone");
    winawdl_applied(&watch, &state, 6, now+92*second, 1);
    awdl_chanseq_init_static(peer->sequence, &CHAN_OPCLASS_6);
    peer->sequence[2] = CHAN_OPCLASS_149;
    awdl_chanseq_init_static(phone->sequence, &CHAN_NULL);
    phone->sequence[0] = phone->sequence[3] = CHAN_OPCLASS_149;
    phone->sequence[8] = CHAN_OPCLASS_6;
    expect(winawdl_windows(&state, now, &w) && w.mobile149==2 && w.slots6 > w.slots149 &&
           !winawdl_choose(&watch, &w, 6, now+104*second, 0) &&
           winawdl_choose(&watch, &w, 6, now+106*second, 0)==149, "prefer mobile overlap at equal reach");
    winawdl_applied(&watch, &state, 149, now+106*second, 1);
    expect(winawdl_windows(&state, now+state.peers.timeout, &w) && !(w.peers6 || w.peers149),
           "expired schedules do not cast votes");
    expect(!winawdl_choose(&watch, &w, 149, now+108*second, 0) &&
           !winawdl_choose(&watch, &w, 149, now+110*second, 0) &&
           winawdl_choose(&watch, &w, 149, now+112*second, 0)==6,
           "lost peer after retune returns to social channel");
    winawdl_applied(&watch, &state, 6, now+112*second, 0);
    expect(!winawdl_choose(&watch, &w, 149, now+114*second, 0) &&
           !winawdl_choose(&watch, &w, 149, now+116*second, 0) &&
           !winawdl_choose(&watch, &w, 149, now+118*second, 0) &&
           state.channel.current.opclass.chan_num == 149, "a rejected return to 6 must also back off");
    expect(!winawdl_choose(&watch, &w, 149, now+172*second, 0) &&
           !winawdl_choose(&watch, &w, 149, now+174*second, 0) &&
           winawdl_choose(&watch, &w, 149, now+176*second, 0)==6, "retry after a full minute and fresh evidence");
    winawdl_applied(&watch, &state, 6, now+176*second, 1);
    expect(watch.not_before >= now+236*second, "avoid oscillation after failed 5 GHz trial");
    w = (struct channel_windows){1, 1, 2, 2, 0, 0};
    expect(!winawdl_choose(&watch, &w, 6, now+237*second, 0) &&
           !winawdl_choose(&watch, &w, 6, now+239*second, 0), "equal slots keep current channel");
    awdl_peer_remove(state.peers.peers, &other, NULL, NULL);
    awdl_chanseq_init_static(peer->sequence, &CHAN_NULL);
    peer->sequence[0].opclass.chan_num = 36;
    winawdl_trial_fixed_channel(1);
    state.sync.aw_counter = 0;
    state.channel.master.opclass.chan_num = 36;
    awdl_chanseq_init_static(state.channel.sequence, &state.channel.master);
    expect(winawdl_is_multicast_eaw(&state, now), "trial on 36 uses target's overlapping slot zero");
    winawdl_trial_fixed_channel(0);
    awdl_peers_free(state.peers.peers);
    printf("%d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}

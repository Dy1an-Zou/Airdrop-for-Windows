/* SPDX-License-Identifier: GPL-3.0-or-later */
#pragma once
#include "tx.h"

int winawdl_init_full_action_frame(uint8_t *, struct awdl_state *,
                                 struct ieee80211_state *, enum awdl_action_type);
int winawdl_multicast_guard(const struct awdl_state *);
int winawdl_peer_slots(const struct awdl_state *, const struct ether_addr *, uint64_t,
                       int *slots6, int *slots149);
void winawdl_trial_fixed_channel(int enabled);

struct channel_windows {
    unsigned peers6, peers149;
    unsigned slots6, slots149;
    unsigned mobile6, mobile149;
};
struct channel_watch {
    uint64_t not_before;
    uint64_t observed;
    int pending;
    unsigned samples;
    int verifying;
    int refused;
};
int winawdl_windows(const struct awdl_state *, uint64_t now, struct channel_windows *);
int winawdl_choose(struct channel_watch *, const struct channel_windows *, int current, uint64_t now, int busy);
void winawdl_applied(struct channel_watch *, struct awdl_state *, int channel, uint64_t now, int accepted);

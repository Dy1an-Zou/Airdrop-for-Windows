/* SPDX-License-Identifier: GPL-3.0-or-later */
/* Compile the real client against a private, per-test pipe. Never open the
 * installed daemon's pipe, an adapter, or a hardware device. */
#include "radio_link.h"
#undef RADIO_LINK_PIPE_NAME
static char private_pipe[128];
#define RADIO_LINK_PIPE_NAME private_pipe
#include "../win/radio_client.c"

int log_log(int level, const char *file, int line, const char *fmt, ...) {
	(void)level; (void)file; (void)line; (void)fmt;
	return 0;
}

enum scenario {
	ROUND_TRIP, OLD_SEQUENCE, OTHER_TARGET, BAD_WIDTH, WRONG_CHANNEL, INVALID_STATUS,
	FALSE_REFUSAL, NONZERO_RESERVED, SHORT_ACK, SECOND_HELLO, DISCONNECT, LATE_ACK
};
struct fixture {
	HANDLE pipe, release;
	enum scenario scenario;
};
struct wire {
	struct radio_link_header header;
	struct radio_link_tune tune;
};
_Static_assert(sizeof(struct wire) == 16, "radio-link tune wire size");
static int checks, failures;
static void expect(int pass, enum scenario scenario, const char *reason) {
	++checks;
	if (!pass) {
		printf("FAIL %d: %s\n", scenario, reason);
		++failures;
	}
}

static int send_bytes(HANDLE pipe, const void *data, DWORD length) {
	DWORD written = 0;
	return WriteFile(pipe, data, length, &written, NULL) && written == length;
}

static DWORD WINAPI mock_radio(void *arg) {
	struct fixture *f = arg;
	const struct {
		struct radio_link_header header;
		struct radio_link_hello hello;
	} greeting = {{RADIO_LINK_HELLO, 0, 8}, {RADIO_LINK_VERSION, 6, 20, {0, 0}}};
	if ((!ConnectNamedPipe(f->pipe, NULL) && GetLastError() != ERROR_PIPE_CONNECTED) ||
	    !send_bytes(f->pipe, &greeting, sizeof(greeting)))
		goto failed;
	for (uint32_t id = 1; id <= (f->scenario == ROUND_TRIP ? 3u : 1u); ++id) {
		struct wire message;
		DWORD got = 0;
		if (!ReadFile(f->pipe, &message, sizeof(message), &got, NULL) || got != sizeof(message) ||
		    message.header.type != RADIO_LINK_TUNE || message.header.reserved || message.header.length != 8 ||
		    message.tune.sequence != id || message.tune.requested != (id == 1 ? 149 : 6) ||
		    message.tune.current != (id == 1 ? 6 : 149) || message.tune.width_mhz != 20 || message.tune.status)
			goto failed;
		message.header.type = RADIO_LINK_TUNE_ACK;
		if (id == 2)
			message.tune.status = 1; /* busy, current channel unchanged */
		else
			message.tune.current = message.tune.requested;
		switch (f->scenario) {
			case ROUND_TRIP: {
				const uint8_t frame[] = {RADIO_LINK_RX, 0, 0, 0, 1, 0, 0, 0, 42};
				if (!send_bytes(f->pipe, frame, sizeof(frame))) goto failed;
				break;
			}
			case OLD_SEQUENCE: --message.tune.sequence; break;
			case OTHER_TARGET: message.tune.requested = 6; break;
			case BAD_WIDTH: message.tune.width_mhz = 40; break;
			case WRONG_CHANNEL: message.tune.current = 6; break;
			case INVALID_STATUS: message.tune.status = 2; message.tune.current = 6; break;
			case FALSE_REFUSAL: message.tune.status = 1; break;
			case NONZERO_RESERVED: message.header.reserved = 1; break;
			case SHORT_ACK: --message.header.length; break;
			case SECOND_HELLO:
				if (!send_bytes(f->pipe, &greeting, sizeof(greeting))) goto failed;
				goto sent;
			case DISCONNECT: DisconnectNamedPipe(f->pipe); return 0;
			case LATE_ACK:
				if (WaitForSingleObject(f->release, TUNE_TIMEOUT_MS + 2000) != WAIT_OBJECT_0)
					goto failed;
				break;
		}
		if (!send_bytes(f->pipe, &message, sizeof(message.header) + message.header.length))
			goto failed;
	}
sent:
	return WaitForSingleObject(f->release, 5000) == WAIT_OBJECT_0 ? 0 : 1;
failed:
	DisconnectNamedPipe(f->pipe);
	return 1;
}

/* Called on the live mock client after the server has sent its final ACK. */
static void exercise_queue(struct radio_client *client) {
	uint8_t frame[RADIO_CLIENT_MAX_FRAME] = {0};
	uint8_t data[RADIO_CLIENT_MAX_FRAME];
	expect(radio_client_pop(client, data) == 1 && data[0] == 42 &&
	       radio_client_pop(client, data) == 1 && data[0] == 42 && !radio_client_has_frame(client),
	       ROUND_TRIP, "all interleaved RX frames delivered");
	struct slot_block *initial = client->blocks;
	expect(initial && !initial->next && BLOCK_SLOTS == 16, ROUND_TRIP, "one small batch on startup");
	queue_frame(client, frame, 0);
	queue_frame(client, frame, sizeof(frame) + 1);
	expect(!radio_client_has_frame(client), ROUND_TRIP, "empty or excessive frames cannot stall queue");
	frame[sizeof(frame) - 1] = 0xe7;
	int valid = SLOT_COUNT == 2048;
	for (int i = 0; i < SLOT_COUNT + 3; ++i) {
		memcpy(frame, &i, sizeof(i));
		if (!queue_frame(client, frame, i == SLOT_COUNT ? sizeof(frame) : sizeof(i))) {
			valid = 0;
			break;
		}
	}
	expect(valid && client->count == SLOT_COUNT && client->dropped == 3, ROUND_TRIP, "full burst capacity and overflow count");
	int blocks = 0;
	for (struct slot_block *block = client->blocks; block; block = block->next)
		++blocks;
	expect(blocks * BLOCK_SLOTS == SLOT_COUNT, ROUND_TRIP, "bounded block growth");
	for (int i = 3; i < SLOT_COUNT + 3; ++i) {
		int length = radio_client_pop(client, data);
		if (length != (int)(i == SLOT_COUNT ? sizeof(frame) : sizeof(i)) ||
		    memcmp(data, &i, sizeof(i)) || (i == SLOT_COUNT && data[sizeof(frame) - 1] != 0xe7))
			valid = 0;
	}
	expect(valid && !radio_client_has_frame(client) && !client->tail, ROUND_TRIP, "FIFO excludes only three oldest frames");
	struct slot_block *peak = client->blocks;
	for (int i = 0; i < SLOT_COUNT; ++i)
		if (!queue_frame(client, frame, 1))
			valid = 0;
	expect(valid && client->blocks == peak && client->count == SLOT_COUNT &&
	       client->dropped == 3 && radio_client_pop(client, data) == 1 && data[0] == frame[0],
	       ROUND_TRIP, "all allocated slots reusable after drain");
	printf("receive queue bytes: idle=%zu, peak=%zu, capacity=%d\n",
	       sizeof(*initial), (size_t)blocks * sizeof(*initial), SLOT_COUNT);
}

static void exercise(enum scenario scenario) {
	snprintf(private_pipe, sizeof(private_pipe), "\\\\.\\pipe\\awdl-tune-test-%lu-%llu-%d",
		 GetCurrentProcessId(), (unsigned long long)GetTickCount64(), scenario);
	struct fixture f = {
		CreateNamedPipeA(private_pipe, PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
				 PIPE_TYPE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 4096, 4096, 0, NULL),
		CreateEventA(NULL, TRUE, FALSE, NULL), scenario
	};
	if (f.pipe == INVALID_HANDLE_VALUE || !f.release) exit(2);
	HANDLE thread = CreateThread(NULL, 0, mock_radio, &f, 0, NULL);
	if (!thread) exit(2);
	struct radio_client *client = radio_client_open(NULL);
	expect(client && radio_client_channel(client) == 6, scenario, "initial channel");
	if (client) {
		ULONGLONG started = GetTickCount64();
		int result = radio_client_tune(client, 149);
		if (scenario == ROUND_TRIP) {
			expect(!result && radio_client_channel(client) == 149, scenario, "confirmed switch");
			expect(radio_client_tune(client, 6) == 1 && radio_client_channel(client) == 149,
			       scenario, "protected refusal");
			expect(!radio_client_tune(client, 6) && radio_client_channel(client) == 6,
			       scenario, "confirmed return");
			uint8_t data[RADIO_CLIENT_MAX_FRAME];
			expect(radio_client_pop(client, data) == 1 && data[0] == 42,
			       scenario, "concurrent frames and replies remain distinct");
			exercise_queue(client);
		} else {
			expect(result == -1 && radio_client_channel(client) == 6, scenario, "no speculative channel");
			expect(radio_client_tune(client, 149) == -1, scenario, "uncertain link cannot be reused");
		}
		if (scenario == LATE_ACK) {
			ULONGLONG elapsed = GetTickCount64() - started;
			expect(elapsed >= TUNE_TIMEOUT_MS - 30 && elapsed < TUNE_TIMEOUT_MS + 1500,
			       scenario, "bounded wait");
			SetEvent(f.release);
			expect(WaitForSingleObject(client->reader, 1500) == WAIT_OBJECT_0 &&
			       radio_client_channel(client) == 6, scenario, "late acknowledgement ignored");
		}
		radio_client_close(client);
	}
	SetEvent(f.release);
	DWORD code = 1;
	if (WaitForSingleObject(thread, 5000) != WAIT_OBJECT_0) exit(2);
	expect(GetExitCodeThread(thread, &code) && code == 0, scenario, "mock observed exact request");
	CloseHandle(thread);
	CloseHandle(f.release);
	CloseHandle(f.pipe);
}

int main(void) {
	for (int i = ROUND_TRIP; i <= LATE_ACK; ++i)
		exercise((enum scenario)i);
	printf("%d radio client checks, %d failures\n", checks, failures);
	return failures ? 1 : 0;
}

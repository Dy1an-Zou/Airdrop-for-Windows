/* SPDX-License-Identifier: GPL-3.0-or-later */
#include "radio_client.h"

#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#include <stdlib.h>
#include <string.h>

#include "log.h"
#include "radio_link.h"

#define SLOT_COUNT 2048
#define BLOCK_SLOTS 16
_Static_assert(SLOT_COUNT % BLOCK_SLOTS == 0, "whole receive blocks");
#define CONNECT_TIMEOUT_MS 15000
#define CONNECT_RETRY_MS 100
#define HELLO_TIMEOUT_MS 10000
#define TUNE_TIMEOUT_MS 3000

struct slot {
	struct slot *next;
	int length;
	uint8_t frame[RADIO_CLIENT_MAX_FRAME];
};

/* Keep burst capacity without charging every idle connection for 2048 frames.
 * The free list is reused at the observed high-water mark, so growth neither
 * moves queued frames nor changes the oldest-first overflow policy. */
struct slot_block {
	struct slot_block *next;
	struct slot slots[BLOCK_SLOTS];
};

struct radio_client {
	HANDLE pipe;
	HANDLE reader;
	HANDLE rx_event;    /* auto-reset: a frame was queued */
	HANDLE hello_event; /* manual-reset: the hello arrived */
	HANDLE tune_event;  /* auto-reset: the tune finished or the reader stopped */
	HANDLE read_done;
	HANDLE write_done;
	CRITICAL_SECTION queue_lock;
	CRITICAL_SECTION write_lock;
	struct slot_block *blocks;
	struct slot *head, *tail, *available;
	int count;
	uint64_t dropped;
	uint32_t version;
	volatile LONG channel;
	uint8_t width_mhz;
	/* One writer owns write_lock through a tune. The reader only takes
	 * queue_lock to validate the matching response and signal the writer. */
	struct radio_link_tune tune;
	int waiting_for_ack;
	volatile LONG failed;
	volatile LONG closing;
	void (*on_disconnect)(void);
};

/* The pipe is overlapped so the reader thread never blocks a send. */
static BOOL finish(struct radio_client *client, OVERLAPPED *io, BOOL started, DWORD *transferred,
		   ULONGLONG deadline) {
	if (!started && GetLastError() != ERROR_IO_PENDING)
		return FALSE;
	/* close may have cancelled the previous I/O just before this one began. */
	if (!started && client->closing)
		CancelIoEx(client->pipe, io);
	if (deadline && !started) {
		ULONGLONG now = GetTickCount64();
		if (now >= deadline || WaitForSingleObject(io->hEvent, (DWORD)(deadline - now)) != WAIT_OBJECT_0) {
			CancelIoEx(client->pipe, io);
			/* The OVERLAPPED and write buffer must outlive cancellation. */
			GetOverlappedResult(client->pipe, io, transferred, TRUE);
			return FALSE;
		}
	}
	return GetOverlappedResult(client->pipe, io, transferred, TRUE);
}

static BOOL read_exact(struct radio_client *client, void *data, DWORD length) {
	uint8_t *bytes = data;
	while (length > 0 && !client->closing) {
		OVERLAPPED io = {.hEvent = client->read_done};
		DWORD got = 0;
		BOOL started = ReadFile(client->pipe, bytes, length, &got, &io);
		if (!finish(client, &io, started, &got, 0) || got == 0)
			return FALSE;
		bytes += got;
		length -= got;
	}
	return length == 0;
}

static BOOL write_all(struct radio_client *client, const void *data, DWORD length, ULONGLONG deadline) {
	const uint8_t *bytes = data;
	while (length > 0) {
		if (deadline && GetTickCount64() >= deadline)
			return FALSE;
		OVERLAPPED io = {.hEvent = client->write_done};
		DWORD put = 0;
		BOOL started = WriteFile(client->pipe, bytes, length, &put, &io);
		if (!finish(client, &io, started, &put, deadline) || put == 0)
			return FALSE;
		bytes += put;
		length -= put;
	}
	return TRUE;
}

static int accept_tune_ack(struct radio_client *client, const struct radio_link_tune *ack) {
	EnterCriticalSection(&client->queue_lock);
	const struct radio_link_tune *request = &client->tune;
	int valid = client->waiting_for_ack && !client->failed &&
		    ack->sequence == request->sequence && ack->requested == request->requested &&
		    ack->width_mhz == 20 && ack->status <= 1 &&
		    ack->current == (ack->status ? request->current : request->requested);
	if (valid) {
		client->tune = *ack;
		client->waiting_for_ack = 0;
		SetEvent(client->tune_event);
	}
	LeaveCriticalSection(&client->queue_lock);
	return valid;
}

/* Called before starting the reader, or under queue_lock with no free slots. */
static BOOL grow_queue(struct radio_client *client) {
	struct slot_block *block = malloc(sizeof(*block));
	if (!block)
		return FALSE;
	block->next = client->blocks;
	client->blocks = block;
	for (int i = 0; i < BLOCK_SLOTS; ++i) {
		block->slots[i].next = client->available;
		client->available = &block->slots[i];
	}
	return TRUE;
}

static void release_head(struct radio_client *client) {
	struct slot *slot = client->head;
	client->head = slot->next;
	if (!client->head)
		client->tail = NULL;
	slot->next = client->available;
	client->available = slot;
	client->count--;
}

static BOOL queue_frame(struct radio_client *client, const uint8_t *frame, uint32_t length) {
	if (!length || length > RADIO_CLIENT_MAX_FRAME)
		return TRUE;
	EnterCriticalSection(&client->queue_lock);
	if (client->count == SLOT_COUNT) {
		/* The loop fell behind: the oldest frame is the least useful one. */
		release_head(client);
		client->dropped++;
	} else if (!client->available && !grow_queue(client)) {
		LeaveCriticalSection(&client->queue_lock);
		log_error("cannot allocate radio receive buffer");
		return FALSE;
	}
	struct slot *slot = client->available;
	client->available = slot->next;
	slot->next = NULL;
	slot->length = (int) length;
	memcpy(slot->frame, frame, length);
	if (client->tail)
		client->tail->next = slot;
	else
		client->head = slot;
	client->tail = slot;
	client->count++;
	LeaveCriticalSection(&client->queue_lock);
	SetEvent(client->rx_event);
	return TRUE;
}

static DWORD WINAPI reader_main(void *arg) {
	struct radio_client *client = arg;
	uint8_t *payload = malloc(RADIO_LINK_MAX_PAYLOAD);
	struct radio_link_header header;

	while (payload && read_exact(client, &header, sizeof(header))) {
		if (header.reserved || header.length > RADIO_LINK_MAX_PAYLOAD ||
		    (header.length && !read_exact(client, payload, header.length)))
			break;
		if (header.type == RADIO_LINK_RX && client->version) {
			if (!queue_frame(client, payload, header.length))
				break;
		} else if (header.type == RADIO_LINK_TUNE_ACK &&
			   header.length == sizeof(struct radio_link_tune)) {
			if (!accept_tune_ack(client, (const void *)payload))
				break;
		} else if (header.type == RADIO_LINK_HELLO && !client->version &&
			   header.length == sizeof(struct radio_link_hello)) {
			const struct radio_link_hello *hello = (const void *) payload;
			if (hello->version != RADIO_LINK_VERSION || hello->reserved[0] || hello->reserved[1])
				break;
			client->version = hello->version;
			InterlockedExchange(&client->channel, hello->channel);
			client->width_mhz = hello->width_mhz;
			SetEvent(client->hello_event);
		} else {
			break;
		}
	}
	free(payload);
	InterlockedExchange(&client->failed, 1);
	SetEvent(client->hello_event);
	SetEvent(client->tune_event);
	if (!client->closing) {
		log_error("radio daemon disconnected");
		if (client->on_disconnect)
			client->on_disconnect();
	}
	return 0;
}

/* The daemon may still be starting, or its single pipe instance may still be
 * tied to a client that just left, so keep trying for a while. */
static HANDLE connect_pipe(void) {
	ULONGLONG deadline = GetTickCount64() + CONNECT_TIMEOUT_MS;
	for (;;) {
		HANDLE pipe = CreateFileA(RADIO_LINK_PIPE_NAME, GENERIC_READ | GENERIC_WRITE, 0,
					  NULL, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, NULL);
		if (pipe != INVALID_HANDLE_VALUE)
			return pipe;
		DWORD error = GetLastError();
		BOOL may_appear = error == ERROR_FILE_NOT_FOUND || error == ERROR_PIPE_BUSY;
		if (!may_appear || GetTickCount64() >= deadline) {
			SetLastError(error);
			return INVALID_HANDLE_VALUE;
		}
		Sleep(CONNECT_RETRY_MS);
	}
}

struct radio_client *radio_client_open(void (*on_disconnect)(void)) {
	HANDLE pipe = connect_pipe();
	if (pipe == INVALID_HANDLE_VALUE) {
		log_error("cannot reach the radio daemon at %s (error %lu)", RADIO_LINK_PIPE_NAME,
			  GetLastError());
		return NULL;
	}

	struct radio_client *client = calloc(1, sizeof(*client));
	if (!client) {
		CloseHandle(pipe);
		return NULL;
	}
	client->pipe = pipe;
	client->on_disconnect = on_disconnect;
	client->rx_event = CreateEventA(NULL, FALSE, FALSE, NULL);
	client->hello_event = CreateEventA(NULL, TRUE, FALSE, NULL);
	client->tune_event = CreateEventA(NULL, FALSE, FALSE, NULL);
	client->read_done = CreateEventA(NULL, TRUE, FALSE, NULL);
	client->write_done = CreateEventA(NULL, TRUE, FALSE, NULL);
	InitializeCriticalSection(&client->queue_lock);
	InitializeCriticalSection(&client->write_lock);
	if (client->rx_event && client->hello_event && client->tune_event &&
	    client->read_done && client->write_done && grow_queue(client))
		client->reader = CreateThread(NULL, 0, reader_main, client, 0, NULL);

	if (!client->reader || WaitForSingleObject(client->hello_event, HELLO_TIMEOUT_MS) != WAIT_OBJECT_0 ||
	    client->failed || client->version != RADIO_LINK_VERSION) {
		log_error("radio daemon did not greet with protocol version %u",
			  RADIO_LINK_VERSION);
		radio_client_close(client);
		return NULL;
	}
	return client;
}

void radio_client_close(struct radio_client *client) {
	if (!client)
		return;
	InterlockedExchange(&client->closing, 1);
	CancelIoEx(client->pipe, NULL);
	if (client->reader) {
		WaitForSingleObject(client->reader, INFINITE);
		CloseHandle(client->reader);
	}
	CloseHandle(client->pipe);
	if (client->rx_event) CloseHandle(client->rx_event);
	if (client->hello_event) CloseHandle(client->hello_event);
	if (client->tune_event) CloseHandle(client->tune_event);
	if (client->read_done) CloseHandle(client->read_done);
	if (client->write_done) CloseHandle(client->write_done);
	DeleteCriticalSection(&client->queue_lock);
	DeleteCriticalSection(&client->write_lock);
	if (client->dropped)
		log_warn("%llu received frames were dropped unread",
			 (unsigned long long) client->dropped);
	while (client->blocks) {
		struct slot_block *block = client->blocks;
		client->blocks = block->next;
		free(block);
	}
	free(client);
}

void *radio_client_rx_event(const struct radio_client *client) {
	return client->rx_event;
}

uint8_t radio_client_channel(const struct radio_client *client) {
	return (uint8_t)InterlockedCompareExchange((volatile LONG *)&client->channel, 0, 0);
}

int radio_client_tune(struct radio_client *client, uint8_t channel) {
	if (!client || (channel != 6 && channel != 149) || client->width_mhz != 20)
		return -1;
	int result = -1;
	EnterCriticalSection(&client->write_lock);
	uint8_t old = radio_client_channel(client);
	if (client->closing || client->failed || (old != 6 && old != 149))
		goto done;
	EnterCriticalSection(&client->queue_lock);
	struct {
		struct radio_link_header header;
		struct radio_link_tune request;
	} message = {{RADIO_LINK_TUNE, 0, sizeof(struct radio_link_tune)},
		     {client->tune.sequence + 1, channel, old, 20, 0}};
	client->tune = message.request;
	client->waiting_for_ack = 1;
	LeaveCriticalSection(&client->queue_lock);
	ULONGLONG deadline = GetTickCount64() + TUNE_TIMEOUT_MS;
	if (message.request.sequence && write_all(client, &message, sizeof(message), deadline)) {
		ULONGLONG now = GetTickCount64();
		if (now < deadline && WaitForSingleObject(client->tune_event, (DWORD)(deadline - now)) == WAIT_OBJECT_0) {
			EnterCriticalSection(&client->queue_lock);
			if (!client->waiting_for_ack && !client->failed && GetTickCount64() < deadline) {
				InterlockedExchange(&client->channel, client->tune.current);
				result = client->tune.status;
			}
			LeaveCriticalSection(&client->queue_lock);
		}
	}
	if (result < 0)
		InterlockedExchange(&client->failed, 1); /* Never reuse a timed out connection. */
done:
	LeaveCriticalSection(&client->write_lock);
	return result;
}

uint8_t radio_client_width_mhz(const struct radio_client *client) {
	return client->width_mhz;
}

int radio_client_pop(struct radio_client *client, uint8_t *frame) {
	int length = 0;
	EnterCriticalSection(&client->queue_lock);
	if (client->count > 0) {
		const struct slot *slot = client->head;
		length = slot->length;
		memcpy(frame, slot->frame, (size_t) length);
		release_head(client);
	}
	LeaveCriticalSection(&client->queue_lock);
	return length;
}

int radio_client_has_frame(struct radio_client *client) {
	EnterCriticalSection(&client->queue_lock);
	int waiting = client->count > 0;
	LeaveCriticalSection(&client->queue_lock);
	return waiting;
}

int radio_client_send(struct radio_client *client, uint16_t type, const uint8_t *payload,
		      uint32_t length) {
	if (type == RADIO_LINK_TUNE || type == RADIO_LINK_TUNE_ACK)
		return -1;
	struct radio_link_header header = {.type = type, .length = length};
	/* Header and frame in one write: one system call a frame, not two. */
	static uint8_t message[sizeof(struct radio_link_header) + RADIO_CLIENT_MAX_FRAME];
	BOOL ok;
	EnterCriticalSection(&client->write_lock);
	if (client->failed || client->closing) {
		ok = FALSE;
	} else if (length <= RADIO_CLIENT_MAX_FRAME) {
		memcpy(message, &header, sizeof(header));
		if (length)
			memcpy(message + sizeof(header), payload, length);
		ok = write_all(client, message, (DWORD) sizeof(header) + length, 0);
	} else {
		ok = write_all(client, &header, sizeof(header), 0) &&
		     write_all(client, payload, length, 0);
	}
	LeaveCriticalSection(&client->write_lock);
	return ok ? 0 : -1;
}

//! The HTTP client for the hub, and the loop that sends one event at a time.

use crate::VERSION;
use crate::queue::Answer;
use crate::server::Shared;
use crate::settings::NotifyTarget;
use axum::body::Body;
use axum::http::{Method, Request, header};
use hyper_util::rt::TokioIo;
use std::future::Future;
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::net::TcpStream;

/// For each attempt, connecting included.
pub const LIMIT: Duration = Duration::from_secs(10);

pub trait Hub: Send + Sync + 'static {
    /// One attempt to post one event.
    fn post(&self, body: Vec<u8>) -> impl Future<Output = Answer> + Send;
}

pub struct HttpHub {
    pub target: NotifyTarget,
}

impl Hub for HttpHub {
    async fn post(&self, body: Vec<u8>) -> Answer {
        match TcpStream::connect(self.target.address).await {
            Ok(stream) => exchange(stream, &self.target, body).await,
            Err(_) => Answer::None,
        }
    }
}

/// One request over a connection of its own. No pool, no redirect, no proxy. Only the status and
/// `Retry-After` are read; the body is dropped unread. The connection is driven inside this future, so
/// dropping it closes the stream.
pub async fn exchange<S>(stream: S, target: &NotifyTarget, body: Vec<u8>) -> Answer
where
    S: AsyncRead + AsyncWrite + Unpin + Send,
{
    let handshake = hyper::client::conn::http1::Builder::new()
        // The smallest hyper allows.
        .max_buf_size(8192)
        .handshake(TokioIo::new(stream))
        .await;
    let Ok((mut sender, connection)) = handshake else {
        return Answer::None;
    };
    let mut request = Request::new(Body::from(body));
    *request.method_mut() = Method::POST;
    *request.uri_mut() = target.path.clone();
    let headers = request.headers_mut();
    headers.insert(header::HOST, target.host.clone());
    headers.insert(header::AUTHORIZATION, target.authorization.clone());
    headers.insert(
        header::CONTENT_TYPE,
        header::HeaderValue::from_static("application/json"),
    );
    if let Ok(agent) = header::HeaderValue::from_str(&format!("melvor-bridge/{VERSION}")) {
        headers.insert(header::USER_AGENT, agent);
    }

    let response = sender.send_request(request);
    tokio::pin!(response, connection);
    let response = tokio::select! {
        biased;
        response = &mut response => response,
        _ = &mut connection => response.await,
    };
    match response {
        Ok(response) => Answer::Status {
            status: response.status().as_u16(),
            retry_after: response
                .headers()
                .get(header::RETRY_AFTER)
                .and_then(|value| value.to_str().ok())
                .and_then(|value| value.parse().ok()),
        },
        Err(_) => Answer::None,
    }
}

/// Sends what waits, in order. It ends only when the bridge is stopping and nothing waits.
pub(crate) async fn send_loop(shared: Arc<Shared>, hub: impl Hub) {
    loop {
        let next = shared.lock().queue.next_to_send();
        let Some(event) = next else {
            if shared.is_stopping() {
                return;
            }
            // `notify_one` keeps a permit, so no wake-up is lost.
            shared.wake.notified().await;
            continue;
        };
        let answer = match serde_json::to_vec(&event) {
            Ok(body) => tokio::time::timeout(LIMIT, hub.post(body))
                .await
                .unwrap_or(Answer::None),
            // It cannot fail for these types. As the hub would say of a broken event.
            Err(_) => Answer::Status {
                status: 400,
                retry_after: None,
            },
        };
        let now = shared.now();
        let outcome = shared.lock().queue.answered(now, answer);
        if let Some(line) = outcome.line {
            shared.log.line(&line);
        }
        if let Some(pause) = outcome.retry_after {
            tokio::time::sleep(pause).await;
        }
    }
}

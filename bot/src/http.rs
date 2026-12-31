//! One request over a connection of its own. No pool, no redirect, no proxy. The connection is driven inside
//! the future, so dropping it closes the stream.
#![deny(
    clippy::indexing_slicing,
    clippy::string_slice,
    clippy::arithmetic_side_effects,
    clippy::unwrap_used,
    clippy::expect_used,
    clippy::panic,
    clippy::unreachable
)]

use axum::body::HttpBody;
use axum::http::{Request, header};
use hyper_util::rt::TokioIo;
use std::future::poll_fn;
use std::pin::Pin;
use tokio::io::{AsyncRead, AsyncWrite};

/// What came of an answer's body.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Body {
    Whole(Vec<u8>),
    /// It ended before its end.
    Broken,
    /// Over the limit. The rest is not read.
    TooLarge,
}

#[derive(Debug)]
pub struct Reply {
    pub status: u16,
    pub retry_after: Option<String>,
    pub body: Body,
}

/// None when no answer's head could be read. `most` is the most bytes of the body that are kept.
pub async fn exchange<S>(
    stream: S,
    request: Request<axum::body::Body>,
    most: usize,
) -> Option<Reply>
where
    S: AsyncRead + AsyncWrite + Unpin + Send,
{
    let (mut sender, connection) = hyper::client::conn::http1::Builder::new()
        // The smallest hyper allows. An answer's head may not be longer.
        .max_buf_size(8192)
        .handshake(TokioIo::new(stream))
        .await
        .ok()?;
    let answer = async {
        let response = sender.send_request(request).await.ok()?;
        let status = response.status().as_u16();
        let retry_after = response
            .headers()
            .get(header::RETRY_AFTER)
            .and_then(|value| value.to_str().ok())
            .map(str::to_owned);
        let mut incoming = response.into_body();
        let mut bytes = Vec::new();
        let body = loop {
            match poll_fn(|context| Pin::new(&mut incoming).poll_frame(context)).await {
                None => break Body::Whole(bytes),
                Some(Err(_)) => break Body::Broken,
                Some(Ok(frame)) => {
                    let Ok(data) = frame.into_data() else {
                        continue;
                    };
                    if bytes.len().saturating_add(data.len()) > most {
                        break Body::TooLarge;
                    }
                    bytes.extend_from_slice(&data);
                }
            }
        };
        Some(Reply {
            status,
            retry_after,
            body,
        })
    };
    tokio::pin!(answer, connection);
    tokio::select! {
        biased;
        answer = &mut answer => answer,
        _ = &mut connection => answer.await,
    }
}

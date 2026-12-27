//! Minimal async HTTP/1.1 client for DevBridge's loopback listener.

use std::collections::HashMap;
use std::io;
use std::net::Ipv4Addr;
use std::time::Duration;
use tokio::io::{AsyncBufRead, AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};
use tokio::net::TcpStream;

/// Generous ceiling for a base64 screenshot, so a bad length header cannot exhaust memory.
const MAX_BODY_BYTES: usize = 256 * 1024 * 1024;

pub struct HttpResponse {
    pub status: u16,
    pub headers: HashMap<String, String>,
    pub body: Vec<u8>,
}

impl HttpResponse {
    pub fn content_type(&self) -> &str {
        self.headers
            .get("content-type")
            .map(|s| s.as_str())
            .unwrap_or("")
    }
}

/// Sends one request. `timeout` covers the whole exchange. Dropping the future closes the socket.
pub async fn localhost_request(
    method: &str,
    port: u16,
    path_and_query: &str,
    token: &str,
    body: Option<&[u8]>,
    timeout: Duration,
) -> Result<HttpResponse, String> {
    tokio::time::timeout(timeout, exchange(method, port, path_and_query, token, body))
        .await
        .map_err(|_| format!("Request timed out after {}ms", timeout.as_millis()))?
        .map_err(|e| format!("127.0.0.1:{port}: {e}"))
}

fn bad_data(message: impl Into<String>) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message.into())
}

async fn exchange(
    method: &str,
    port: u16,
    path_and_query: &str,
    token: &str,
    body: Option<&[u8]>,
) -> io::Result<HttpResponse> {
    let mut stream = TcpStream::connect((Ipv4Addr::LOCALHOST, port)).await?;
    let _ = stream.set_nodelay(true);

    let mut req = format!(
        "{method} {path_and_query} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {token}\r\nConnection: close\r\n"
    )
    .into_bytes();
    if let Some(payload) = body {
        req.extend_from_slice(
            format!(
                "Content-Type: application/json\r\nContent-Length: {}\r\n",
                payload.len()
            )
            .as_bytes(),
        );
    }
    req.extend_from_slice(b"\r\n");
    req.extend_from_slice(body.unwrap_or_default());
    stream.write_all(&req).await?;
    stream.flush().await?;

    read_response(&mut BufReader::new(stream)).await
}

async fn read_response<R: AsyncBufRead + Unpin>(reader: &mut R) -> io::Result<HttpResponse> {
    let mut status_line = String::new();
    if reader.read_line(&mut status_line).await? == 0 {
        return Err(bad_data("Empty response from server"));
    }
    let status: u16 = status_line
        .split_whitespace()
        .nth(1)
        .and_then(|s| s.parse().ok())
        .ok_or_else(|| bad_data(format!("Malformed HTTP status line: {}", status_line.trim())))?;

    let mut headers = HashMap::new();
    loop {
        let mut line = String::new();
        let n = reader.read_line(&mut line).await?;
        if n == 0 || line == "\r\n" || line == "\n" {
            break;
        }
        if let Some((k, v)) = line.split_once(':') {
            headers.insert(k.trim().to_ascii_lowercase(), v.trim().to_string());
        }
    }

    let is_chunked = headers
        .get("transfer-encoding")
        .is_some_and(|v| v.to_ascii_lowercase().contains("chunked"));
    let content_length = headers
        .get("content-length")
        .and_then(|v| v.parse::<usize>().ok());

    let mut body = Vec::new();
    if is_chunked {
        read_chunked(reader, &mut body).await?;
    } else if let Some(len) = content_length {
        read_exact_into(reader, &mut body, len).await?;
    } else {
        reader.take(MAX_BODY_BYTES as u64).read_to_end(&mut body).await?;
    }

    Ok(HttpResponse { status, headers, body })
}

async fn read_exact_into<R: AsyncBufRead + Unpin>(
    reader: &mut R,
    out: &mut Vec<u8>,
    len: usize,
) -> io::Result<()> {
    let start = out.len();
    let end = start
        .checked_add(len)
        .filter(|&end| end <= MAX_BODY_BYTES)
        .ok_or_else(|| bad_data("Response body too large"))?;
    out.resize(end, 0);
    reader.read_exact(&mut out[start..]).await?;
    Ok(())
}

async fn read_chunked<R: AsyncBufRead + Unpin>(
    reader: &mut R,
    out: &mut Vec<u8>,
) -> io::Result<()> {
    loop {
        let mut size_line = String::new();
        if reader.read_line(&mut size_line).await? == 0 {
            return Err(bad_data("Connection closed inside chunked body"));
        }
        let hex = size_line.split(';').next().unwrap_or("").trim();
        let size = usize::from_str_radix(hex, 16)
            .map_err(|_| bad_data(format!("Invalid chunk size: {hex}")))?;
        if size == 0 {
            return Ok(());
        }
        read_exact_into(reader, out, size).await?;
        let mut crlf = String::new();
        reader.read_line(&mut crlf).await?;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    async fn parse(raw: &str) -> io::Result<HttpResponse> {
        read_response(&mut BufReader::new(raw.as_bytes())).await
    }

    #[tokio::test]
    async fn reads_content_length_and_chunked_bodies() {
        let r = parse("HTTP/1.1 200 OK\r\nContent-Type: a/b\r\nContent-Length: 3\r\n\r\nabcEXTRA")
            .await
            .unwrap();
        assert_eq!((r.status, r.content_type(), r.body.as_slice()), (200, "a/b", &b"abc"[..]));
        let r = parse("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n2;x=y\r\nde\r\n0\r\n\r\n")
            .await
            .unwrap();
        assert_eq!(r.body, b"abcde");
    }

    #[tokio::test]
    async fn rejects_oversized_and_truncated_bodies() {
        assert!(parse("HTTP/1.1 200 OK\r\nContent-Length: 99999999999\r\n\r\n").await.is_err());
        assert!(parse("HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nab").await.is_err());
        assert!(parse("").await.is_err());
    }
}

//! The game-neutral core of the NeoUMM installer. Every entry point (the app, the CLI and, later, the in-game
//! manager through FFI) goes through these functions, so they all change a game folder the same way.
//!
//! - [`journal`]: every change to a game folder is a transaction, written down before it is made, so it can be
//!   undone, and a crash halfway is rolled back on the next start.
//! - [`state`]: what the installer installed (`NeoUMM/state.lock`), and [`pending`]: changes waiting for the game
//!   to close.
//! - [`game`]: what a game module provides; [`layout`] reads a game folder the way the in-game NeoUMM does.
//! - [`provider`]: mod sources as data, and [`modules`]: the bundles they come in (modlist.org built in, TUF
//!   downloaded when ADOFAI is installed). [`archive`] turns a download into files.
//! - [`ops`]: installing, removing, toggling and updating mods, and profiles.
//! - [`snapshot`]: profiles stored like git commits.

pub mod archive;
pub mod dotnet;
pub mod fsx;
pub mod game;
pub mod hash;
pub mod journal;
pub mod i18n;
pub mod layout;
pub mod modules;
pub mod ops;
pub mod pending;
pub mod provider;
pub mod release;
pub mod settings;
pub mod snapshot;
pub mod state;
pub mod steam;
pub mod vanilla_umm;
pub mod version;

/// The installer's folder inside a game folder: state, pending changes and the journal.
pub const DATA_DIR: &str = "NeoUMM";

/// Schema version written as the first field of every JSON file the installer owns.
pub const SCHEMA: u32 = 1;

package org.selfhosted.devcon

import android.content.ContentValues
import android.content.Context
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import org.json.JSONArray
import org.json.JSONObject

/** Small SQLite store: paired clients (host), audit log, location history, known peers (client). */
class Db(ctx: Context) : SQLiteOpenHelper(ctx, "devcon.db", null, 1) {

    init { setWriteAheadLoggingEnabled(true) }

    override fun onCreate(db: SQLiteDatabase) {
        db.execSQL("CREATE TABLE paired(fp TEXT PRIMARY KEY, device_id TEXT, name TEXT, platform TEXT, paired_at INTEGER)")
        db.execSQL("CREATE TABLE audit(id INTEGER PRIMARY KEY AUTOINCREMENT, time INTEGER, client TEXT, action TEXT, target TEXT, result TEXT)")
        db.execSQL("CREATE INDEX audit_time ON audit(time)")
        db.execSQL("CREATE TABLE loc(time INTEGER, lat REAL, lon REAL, acc REAL, provider TEXT)")
        db.execSQL("CREATE INDEX loc_time ON loc(time)")
        db.execSQL("CREATE TABLE peers(id TEXT PRIMARY KEY, fp TEXT, name TEXT, platform TEXT, address TEXT, port INTEGER, upload_path TEXT, bio_pw TEXT, added_at INTEGER)")
    }

    override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) {}

    // ---------- paired clients (host side) ----------
    data class Paired(val fp: String, val deviceId: String, val name: String, val platform: String, val pairedAt: Long)

    fun addPaired(p: Paired) {
        writableDatabase.insertWithOnConflict("paired", null, ContentValues().apply {
            put("fp", p.fp); put("device_id", p.deviceId); put("name", p.name)
            put("platform", p.platform); put("paired_at", p.pairedAt)
        }, SQLiteDatabase.CONFLICT_REPLACE)
    }

    fun paired(fp: String): Paired? = pairedList().firstOrNull { it.fp == fp }

    fun pairedList(): List<Paired> {
        val out = ArrayList<Paired>()
        readableDatabase.rawQuery("SELECT fp, device_id, name, platform, paired_at FROM paired ORDER BY paired_at", null).use { c ->
            while (c.moveToNext()) out.add(Paired(c.getString(0), c.getString(1), c.getString(2), c.getString(3), c.getLong(4)))
        }
        return out
    }

    fun removePaired(fpOrId: String): Paired? {
        val p = pairedList().firstOrNull { it.fp == fpOrId || it.deviceId == fpOrId } ?: return null
        writableDatabase.delete("paired", "fp=?", arrayOf(p.fp))
        return p
    }

    // ---------- audit ----------
    fun audit(client: String, action: String, target: String, result: String) {
        try {
            writableDatabase.insert("audit", null, ContentValues().apply {
                put("time", System.currentTimeMillis()); put("client", client)
                put("action", action); put("target", target.take(500)); put("result", result)
            })
        } catch (_: Exception) {}
    }

    fun auditList(limit: Int): JSONArray {
        val arr = JSONArray()
        readableDatabase.rawQuery("SELECT time, client, action, target, result FROM audit ORDER BY id DESC LIMIT ?",
            arrayOf(limit.coerceIn(1, 5000).toString())).use { c ->
            while (c.moveToNext()) arr.put(JSONObject().put("time", c.getLong(0)).put("client", c.getString(1))
                .put("action", c.getString(2)).put("target", c.getString(3)).put("result", c.getString(4)))
        }
        return arr
    }

    // ---------- location ----------
    fun addLocation(time: Long, lat: Double, lon: Double, acc: Float, provider: String) {
        writableDatabase.insert("loc", null, ContentValues().apply {
            put("time", time); put("lat", lat); put("lon", lon); put("acc", acc.toDouble()); put("provider", provider)
        })
    }

    fun locations(from: Long, to: Long): JSONArray {
        val arr = JSONArray()
        readableDatabase.rawQuery("SELECT time, lat, lon, acc, provider FROM loc WHERE time>=? AND time<=? ORDER BY time LIMIT 20000",
            arrayOf(from.toString(), to.toString())).use { c ->
            while (c.moveToNext()) arr.put(JSONObject().put("time", c.getLong(0)).put("lat", c.getDouble(1))
                .put("lon", c.getDouble(2)).put("acc", c.getDouble(3)).put("provider", c.getString(4)))
        }
        return arr
    }

    fun lastLocationTime(): Long = readableDatabase.rawQuery("SELECT MAX(time) FROM loc", null).use { c ->
        if (c.moveToFirst() && !c.isNull(0)) c.getLong(0) else 0L
    }

    /** Retention: audit 30 days (§1.7), location 90 days. */
    fun purge() {
        val now = System.currentTimeMillis()
        writableDatabase.delete("audit", "time<?", arrayOf((now - 30L * 86_400_000).toString()))
        writableDatabase.delete("loc", "time<?", arrayOf((now - 90L * 86_400_000).toString()))
    }

    // ---------- peers (client side) ----------
    data class Peer(
        val id: String, val fp: String, val name: String, val platform: String,
        val address: String, val port: Int, val uploadPath: String?, val bioPw: String?, val addedAt: Long,
    )

    fun savePeer(p: Peer) {
        writableDatabase.insertWithOnConflict("peers", null, ContentValues().apply {
            put("id", p.id); put("fp", p.fp); put("name", p.name); put("platform", p.platform)
            put("address", p.address); put("port", p.port); put("upload_path", p.uploadPath)
            put("bio_pw", p.bioPw); put("added_at", p.addedAt)
        }, SQLiteDatabase.CONFLICT_REPLACE)
    }

    fun peers(): List<Peer> {
        val out = ArrayList<Peer>()
        readableDatabase.rawQuery("SELECT id, fp, name, platform, address, port, upload_path, bio_pw, added_at FROM peers ORDER BY added_at", null).use { c ->
            while (c.moveToNext()) out.add(Peer(c.getString(0), c.getString(1), c.getString(2), c.getString(3),
                c.getString(4), c.getInt(5), c.getString(6), c.getString(7), c.getLong(8)))
        }
        return out
    }

    fun peer(id: String): Peer? = peers().firstOrNull { it.id == id }

    fun removePeer(id: String) { writableDatabase.delete("peers", "id=?", arrayOf(id)) }
}

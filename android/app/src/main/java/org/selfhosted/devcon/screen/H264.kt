package org.selfhosted.devcon.screen

/** Just enough H.264 SPS parsing to get the frame size and the WebCodecs codec string (avc1.PPCCLL). */
object H264 {
    class SpsInfo(val width: Int, val height: Int, val codec: String)

    /** Finds the first SPS NAL (type 7) in Annex-B [data] and parses it. */
    fun findSps(data: ByteArray, len: Int = data.size): SpsInfo? {
        var i = 0
        while (i + 3 < len) {
            val sc3 = data[i].toInt() == 0 && data[i + 1].toInt() == 0 && data[i + 2].toInt() == 1
            if (sc3) {
                val start = i + 3
                if (start < len && (data[start].toInt() and 0x1f) == 7) {
                    var end = start
                    while (end + 2 < len && !(data[end].toInt() == 0 && data[end + 1].toInt() == 0 &&
                            (data[end + 2].toInt() == 1 || data[end + 2].toInt() == 0))) end++
                    if (end + 2 >= len) end = len
                    return try { parse(data.copyOfRange(start, end)) } catch (e: Exception) { null }
                }
                i = start
            } else i++
        }
        return null
    }

    private class Bits(val b: ByteArray) {
        var pos = 0
        fun bit(): Int {
            val v = (b[pos ushr 3].toInt() ushr (7 - (pos and 7))) and 1
            pos++
            return v
        }
        fun bits(n: Int): Int { var v = 0; repeat(n) { v = (v shl 1) or bit() }; return v }
        fun ue(): Int {
            var zeros = 0
            while (bit() == 0) { zeros++; if (zeros > 31) throw IllegalStateException("bad ue") }
            return ((1 shl zeros) - 1) + (if (zeros > 0) bits(zeros) else 0)
        }
        fun se(): Int { val k = ue(); return if (k and 1 == 1) (k + 1) / 2 else -(k / 2) }
    }

    private fun unescape(nal: ByteArray): ByteArray {
        val out = java.io.ByteArrayOutputStream(nal.size)
        var zeros = 0
        for (x in nal) {
            val v = x.toInt() and 0xff
            if (zeros >= 2 && v == 3) { zeros = 0; continue }
            out.write(v)
            zeros = if (v == 0) zeros + 1 else 0
        }
        return out.toByteArray()
    }

    fun parse(nal: ByteArray): SpsInfo {
        val rbsp = unescape(nal)
        val profile = rbsp[1].toInt() and 0xff
        val constraints = rbsp[2].toInt() and 0xff
        val level = rbsp[3].toInt() and 0xff
        val r = Bits(rbsp)
        r.pos = 32 // header byte + profile + constraints + level
        r.ue() // seq_parameter_set_id
        var chroma = 1
        var separateColour = 0
        if (profile in setOf(100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135)) {
            chroma = r.ue()
            if (chroma == 3) separateColour = r.bit()
            r.ue(); r.ue() // bit depths
            r.bit() // qpprime_y_zero_transform_bypass_flag
            if (r.bit() == 1) { // seq_scaling_matrix_present_flag
                val count = if (chroma != 3) 8 else 12
                for (i in 0 until count) {
                    if (r.bit() == 1) {
                        val size = if (i < 6) 16 else 64
                        var last = 8; var next = 8
                        for (j in 0 until size) {
                            if (next != 0) next = (last + r.se() + 256) % 256
                            last = if (next == 0) last else next
                        }
                    }
                }
            }
        }
        r.ue() // log2_max_frame_num_minus4
        when (r.ue()) { // pic_order_cnt_type
            0 -> r.ue()
            1 -> { r.bit(); r.se(); r.se(); val n = r.ue(); repeat(n) { r.se() } }
        }
        r.ue() // max_num_ref_frames
        r.bit() // gaps_in_frame_num_value_allowed_flag
        val wMbs = r.ue() + 1
        val hMapUnits = r.ue() + 1
        val frameMbsOnly = r.bit()
        if (frameMbsOnly == 0) r.bit()
        r.bit() // direct_8x8_inference_flag
        var cl = 0; var cr = 0; var ct = 0; var cb = 0
        if (r.bit() == 1) { cl = r.ue(); cr = r.ue(); ct = r.ue(); cb = r.ue() }
        val (subW, subH) = when {
            separateColour == 1 || chroma == 0 -> 1 to 1
            chroma == 1 -> 2 to 2
            chroma == 2 -> 2 to 1
            else -> 1 to 1
        }
        val cropUnitX = if (chroma == 0 || separateColour == 1) 1 else subW
        val cropUnitY = (if (chroma == 0 || separateColour == 1) 1 else subH) * (2 - frameMbsOnly)
        val width = wMbs * 16 - (cl + cr) * cropUnitX
        val height = (2 - frameMbsOnly) * hMapUnits * 16 - (ct + cb) * cropUnitY
        val codec = "avc1." + "%02x%02x%02x".format(profile, constraints, level)
        return SpsInfo(width, height, codec)
    }
}

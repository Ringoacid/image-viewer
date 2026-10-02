/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */
// SPDX-License-Identifier: MPL-2.0
// C# adaptation of Mozilla's FormatUserChoiceString and HashString:
// https://github.com/mozilla/gecko-dev/blob/master/browser/components/shell/WindowsUserChoice.cpp
// The same algorithm is used by MPC-BE. This file remains under MPL-2.0.

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ImageViewer.Helpers.Associations;

/// <summary>
/// Windows の UserChoice に記録する検証用ハッシュを生成します。
/// このクラス自体はレジストリを読み書きしません。
/// </summary>
public static class UserChoiceHash
{
    private const string UserExperience =
        "User Choice set via Windows User Experience " +
        "{D18B6DD5-6124-4341-9318-804003BAFA0B}";

    /// <summary>
    /// 拡張子、ユーザー SID、ProgID、キーの UTC 更新時刻からハッシュを生成します。
    /// 時刻は Windows の処理と同じく分単位に切り捨てます。
    /// </summary>
    public static string Generate(string extension, string userSid, string progId, DateTime utcTimestamp)
    {
        ValidateIdentifier(extension, nameof(extension));
        ValidateIdentifier(userSid, nameof(userSid));
        ValidateIdentifier(progId, nameof(progId));
        if (utcTimestamp.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("UTC の日時を指定してください。", nameof(utcTimestamp));
        }

        var roundedTimestamp = new DateTime(
            utcTimestamp.Ticks - utcTimestamp.Ticks % TimeSpan.TicksPerMinute,
            DateTimeKind.Utc);
        var fileTime = (ulong)roundedTimestamp.ToFileTimeUtc();

        // FILETIME の上位・下位 DWORD を各 8 桁で連結した形式と同じです。
        var input = (extension + userSid + progId +
            fileTime.ToString("x16", CultureInfo.InvariantCulture) + UserExperience)
            .ToLowerInvariant();
        // MD5 は終端 NUL を含む UTF-16LE 全体に対して計算します。
        var inputBytes = Encoding.Unicode.GetBytes(input + '\0');
        var md5 = MD5.HashData(inputBytes);
        var md5First = BinaryPrimitives.ReadUInt32LittleEndian(md5.AsSpan(0, 4)) | 1u;
        var md5Second = BinaryPrimitives.ReadUInt32LittleEndian(md5.AsSpan(4, 4)) | 1u;

        uint[,] firstConstants =
        {
            { md5First, 0xCF98B111u, 0x87085B9Fu, 0x12CEB96Du, 0x257E1D83u },
            { md5Second, 0xA27416F5u, 0xD38396FFu, 0x7C932B89u, 0xBFA49F69u }
        };
        uint[,] secondConstants =
        {
            { md5First, 0xEF0569FBu, 0x689B6B9Fu, 0x79F8A395u, 0xC3EFEA97u },
            { md5Second, 0xC31713DBu, 0xDDCD1F0Fu, 0x59C3AF2Du, 0x35BD1EC9u }
        };

        uint first = 0;
        uint second = 0;
        uint firstTotal = 0;
        uint secondTotal = 0;

        // 8 バイトに満たない末尾は、この段階のスクランブルでは無視します。
        // DWORD の演算は C++ と同じく 32 ビットで桁あふれさせます。
        unchecked
        {
            for (var block = 0; block < inputBytes.Length / 8; block++)
            {
                for (var word = 0; word < 2; word++)
                {
                    var value = BinaryPrimitives.ReadUInt32LittleEndian(
                        inputBytes.AsSpan((block * 2 + word) * 4, 4));

                    first += value;
                    first *= firstConstants[word, 0];
                    first = SwapWords(first) * firstConstants[word, 1];
                    first = SwapWords(first) * firstConstants[word, 2];
                    first = SwapWords(first) * firstConstants[word, 3];
                    first = SwapWords(first) * firstConstants[word, 4];
                    firstTotal += first;

                    second += value;
                    second = SwapWords(second) * secondConstants[word, 1] +
                        second * secondConstants[word, 0];
                    second = (second >> 16) * secondConstants[word, 2] +
                        second * secondConstants[word, 3];
                    second = SwapWords(second) * secondConstants[word, 4] + second;
                    secondTotal += second;
                }
            }
        }

        Span<byte> hashBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(hashBytes, first ^ second);
        BinaryPrimitives.WriteUInt32LittleEndian(hashBytes[4..], firstTotal ^ secondTotal);
        return Convert.ToBase64String(hashBytes);
    }

    private static uint SwapWords(uint value) => (value >> 16) | (value << 16);

    private static void ValidateIdentifier(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Contains('\0'))
        {
            throw new ArgumentException("識別子に NUL 文字は使用できません。", parameterName);
        }
    }
}
